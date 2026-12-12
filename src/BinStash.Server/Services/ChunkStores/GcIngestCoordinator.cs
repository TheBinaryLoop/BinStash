// Copyright (C) 2025-2026  Lukas Eßmann
// 
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
// 
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
// 
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Collections.Concurrent;
using BinStash.Contracts.Hashing;
using BinStash.Core.Entities;

namespace BinStash.Server.Services.ChunkStores;

/// <summary>
/// Orders ingest against garbage collection on each chunk store, so that no interleaving of the two
/// can lose an object a committed release needs (audit F07, F09). In-process by design: the store
/// lock (<c>.binstash.lock</c>) guarantees one server process per store.
/// </summary>
/// <remarks>
/// <para>Two mechanisms, both independent of timing:</para>
/// <list type="number">
///   <item>
///     <strong>A per-store reader–writer gate.</strong> Every ingest step that stores an object and
///     then writes its catalogue row (and lifts its quarantine) holds the gate shared from the store
///     write to the commit (<see cref="EnterIngestWriteAsync"/>). A collection holds it exclusive
///     only for short decisions: quarantining one bucket's candidates, condemning one bucket's
///     expired tombstones. So each decision sees every such ingest step either completely or not at
///     all — never a store write whose row is still to come.
///   </item>
///   <item>
///     <strong>Late roots.</strong> A release finalized after the mark phase read the release list
///     is invisible to the mark set. Finalize therefore registers every object its release names
///     (<see cref="BeginFinalize"/>) before it lifts any quarantine, and a running collection never
///     quarantines or reclaims a registered object. Registrations of finalizes already in flight
///     when a run starts are copied into it, and a finalize that completed before the run started
///     has committed its release, which the mark phase then reads.
///   </item>
/// </list>
/// <para>
/// The invariant this gives: an object is quarantined or reclaimed only if, at the moment of that
/// decision, it is neither marked from a release the run read, nor named by a release being or
/// already finalized since the run started, nor written by an ingest step whose row is not yet
/// committed. Whatever finalize resurrects is either registered first (so never quarantined by this
/// run) or quarantined before it registered (so the resurrection that follows lifts it).
/// </para>
/// </remarks>
public sealed class GcIngestCoordinator
{
    private readonly ConcurrentDictionary<Guid, StoreState> _stores = new();

    private StoreState StateOf(Guid chunkStoreId) => _stores.GetOrAdd(chunkStoreId, static _ => new StoreState());

    /// <summary>
    /// Holds the store's gate shared, for one ingest step: store the objects, then commit their rows
    /// and quarantine lifts. Keep it to that — a collection waits for every holder.
    /// </summary>
    public Task<IAsyncDisposable> EnterIngestWriteAsync(Guid chunkStoreId, CancellationToken ct = default)
        => StateOf(chunkStoreId).Gate.EnterReadAsync(ct);

    /// <summary>Holds the store's gate exclusive, for one collector decision.</summary>
    public Task<IAsyncDisposable> EnterCollectorSectionAsync(Guid chunkStoreId, CancellationToken ct = default)
    {
        var entered = StateOf(chunkStoreId).Gate.EnterWriteAsync(ct);
        if (!entered.IsCompleted)
            CollectorWaiting?.Invoke(chunkStoreId);
        return entered;
    }

    /// <summary>
    /// Test seam: raised when a collector decision has to wait for ingest steps in flight. Lets a
    /// test release a paused ingest step exactly when the collector is blocked on it.
    /// </summary>
    internal Action<Guid>? CollectorWaiting { get; set; }

    /// <summary>
    /// Starts a finalize's registration. Dispose it once the release is committed (or the finalize
    /// failed); until then its roots are protected from any collection on the store.
    /// </summary>
    public GcFinalizeRegistration BeginFinalize(Guid chunkStoreId)
    {
        var state = StateOf(chunkStoreId);
        var registration = new GcFinalizeRegistration(state);
        state.InFlight[registration] = 0;
        return registration;
    }

    /// <summary>
    /// Begins a collection run on the store and returns its late-root set. Must be called before the
    /// mark phase reads the release list.
    /// </summary>
    /// <exception cref="InvalidOperationException">A run is already active on the store.</exception>
    public async Task<GcRunRoots> StartRunAsync(Guid chunkStoreId, CancellationToken ct = default)
    {
        var state = StateOf(chunkStoreId);
        await using (await state.Gate.EnterWriteAsync(ct).ConfigureAwait(false))
        {
            if (state.ActiveRun is not null)
                throw new InvalidOperationException($"A garbage-collection run is already active on chunk store {chunkStoreId}.");

            var run = new GcRunRoots(chunkStoreId);
            foreach (var registration in state.InFlight.Keys)
                registration.CopyInto(run);

            state.ActiveRun = run;
            return run;
        }
    }

    /// <summary>Ends <paramref name="run"/>. Idempotent.</summary>
    public void EndRun(GcRunRoots run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var state = StateOf(run.ChunkStoreId);
        Interlocked.CompareExchange(ref state.ActiveRunField, null, run);
    }

    internal sealed class StoreState
    {
        public readonly AsyncReaderWriterGate Gate = new();
        public readonly ConcurrentDictionary<GcFinalizeRegistration, byte> InFlight = new();
        public GcRunRoots? ActiveRunField;

        public GcRunRoots? ActiveRun
        {
            get => Volatile.Read(ref ActiveRunField);
            set => Volatile.Write(ref ActiveRunField, value);
        }
    }
}

/// <summary>
/// The objects a finalize in progress depends on. See <see cref="GcIngestCoordinator"/>.
/// </summary>
public sealed class GcFinalizeRegistration : IAsyncDisposable
{
    private readonly GcIngestCoordinator.StoreState _state;
    private readonly ConcurrentDictionary<(GcObjectCategory, Hash32), byte> _objects = new();
    private readonly ConcurrentDictionary<string, byte> _packages = new(StringComparer.OrdinalIgnoreCase);

    internal GcFinalizeRegistration(GcIngestCoordinator.StoreState state) => _state = state;

    /// <summary>
    /// Registers <paramref name="hashes"/> as needed by this finalize. Call before lifting their
    /// quarantine: from the moment this returns, no collection quarantines or reclaims them.
    /// </summary>
    public async Task AddRootsAsync(GcObjectCategory category, IEnumerable<Hash32> hashes, CancellationToken ct = default)
    {
        await using (await _state.Gate.EnterReadAsync(ct).ConfigureAwait(false))
        {
            var run = _state.ActiveRun;
            foreach (var hash in hashes)
            {
                _objects.TryAdd((category, hash), 0);
                run?.Add(category, hash);
            }
        }
    }

    /// <summary>Registers the release-definition package this finalize writes.</summary>
    public async Task AddReleasePackageAsync(string hashHex, CancellationToken ct = default)
    {
        await using (await _state.Gate.EnterReadAsync(ct).ConfigureAwait(false))
        {
            _packages.TryAdd(hashHex, 0);
            _state.ActiveRun?.AddReleasePackage(hashHex);
        }
    }

    /// <summary>Called by a starting run, under the exclusive gate.</summary>
    internal void CopyInto(GcRunRoots run)
    {
        foreach (var (category, hash) in _objects.Keys)
            run.Add(category, hash);
        foreach (var package in _packages.Keys)
            run.AddReleasePackage(package);
    }

    public ValueTask DisposeAsync()
    {
        _state.InFlight.TryRemove(this, out _);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Objects named by releases finalized while a collection run is active (late roots). Read by the
/// collector inside its exclusive sections; written by finalizes under the shared gate.
/// </summary>
public sealed class GcRunRoots
{
    private readonly ConcurrentDictionary<(GcObjectCategory, Hash32), byte> _objects = new();
    private readonly ConcurrentDictionary<string, byte> _packages = new(StringComparer.OrdinalIgnoreCase);

    internal GcRunRoots(Guid chunkStoreId) => ChunkStoreId = chunkStoreId;

    public Guid ChunkStoreId { get; }

    /// <summary>How many objects are registered.</summary>
    public int Count => _objects.Count;

    public bool Contains(GcObjectCategory category, Hash32 hash) => _objects.ContainsKey((category, hash));

    public bool ContainsReleasePackage(string hashHex) => _packages.ContainsKey(hashHex);

    internal void Add(GcObjectCategory category, Hash32 hash) => _objects.TryAdd((category, hash), 0);

    internal void AddReleasePackage(string hashHex) => _packages.TryAdd(hashHex, 0);
}

/// <summary>
/// A writer-preferring asynchronous reader–writer lock: once a writer waits, new readers queue
/// behind it, so a steady stream of ingest cannot starve a collector decision.
/// </summary>
internal sealed class AsyncReaderWriterGate
{
    private readonly Lock _sync = new();
    private readonly LinkedList<TaskCompletionSource<IAsyncDisposable>> _waitingReaders = new();
    private readonly LinkedList<TaskCompletionSource<IAsyncDisposable>> _waitingWriters = new();
    private int _readers;
    private bool _writer;

    public Task<IAsyncDisposable> EnterReadAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (!_writer && _waitingWriters.Count == 0)
            {
                _readers++;
                return Task.FromResult<IAsyncDisposable>(new Releaser(this, write: false));
            }

            return Enqueue(_waitingReaders, ct);
        }
    }

    public Task<IAsyncDisposable> EnterWriteAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (!_writer && _readers == 0)
            {
                _writer = true;
                return Task.FromResult<IAsyncDisposable>(new Releaser(this, write: true));
            }

            return Enqueue(_waitingWriters, ct);
        }
    }

    /// <summary>Must be called under <see cref="_sync"/>.</summary>
    private Task<IAsyncDisposable> Enqueue(LinkedList<TaskCompletionSource<IAsyncDisposable>> queue, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var tcs = new TaskCompletionSource<IAsyncDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = queue.AddLast(tcs);

        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(() =>
            {
                lock (_sync)
                {
                    // Only a waiter still queued is cancelled; one already granted keeps its grant.
                    if (node.List is null)
                        return;

                    queue.Remove(node);

                    // A cancelled writer may have been the only thing holding readers back.
                    if (ReferenceEquals(queue, _waitingWriters))
                        GrantUnderLock();
                }

                tcs.TrySetCanceled(ct);
            });

            _ = tcs.Task.ContinueWith(static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                registration, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return tcs.Task;
    }

    private void Release(bool write)
    {
        lock (_sync)
        {
            if (write)
                _writer = false;
            else
                _readers--;

            GrantUnderLock();
        }
    }

    /// <summary>Hands the gate to whoever may have it now. Must be called under <see cref="_sync"/>.</summary>
    private void GrantUnderLock()
    {
        if (_writer)
            return;

        if (_waitingWriters.Count > 0)
        {
            if (_readers > 0)
                return;

            var next = _waitingWriters.First!;
            _waitingWriters.RemoveFirst();
            _writer = true;
            next.Value.TrySetResult(new Releaser(this, write: true));
            return;
        }

        while (_waitingReaders.Count > 0)
        {
            var next = _waitingReaders.First!;
            _waitingReaders.RemoveFirst();
            _readers++;
            next.Value.TrySetResult(new Releaser(this, write: false));
        }
    }

    private sealed class Releaser(AsyncReaderWriterGate gate, bool write) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release(write);
            return ValueTask.CompletedTask;
        }
    }
}
