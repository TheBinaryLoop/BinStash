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
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Core.Storage.Stats;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Storage.Durability;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Infrastructure.Storage.Gc;
using BinStash.Infrastructure.Storage.Indexing;
using BinStash.Infrastructure.Storage.Packing;
using BinStash.Infrastructure.Storage.Stats;
using Blake3;
using Microsoft.Extensions.Logging;

namespace BinStash.Infrastructure.Storage;

/// <summary>
/// High-level API for chunk, file-definition, and release-package storage.
/// </summary>
public class ObjectStore : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Default pack file size cap. Pack files are append-only and rotate at this size; keeping
    /// them bounded is what lets compaction rewrite one without reading the whole bucket.
    /// </summary>
    public const long DefaultMaxPackSize = 4L * 1024 * 1024 * 1024; // 4 GiB

    private readonly long _maxPackSize;
    private readonly string _basePath;
    private readonly AsyncLruHandlerCache<HandlerCacheKey> _handlerCache;
    private readonly ConcurrentBag<string> _rebuildFailures = new();

    /// <summary>
    /// One entry per bucket that failed during the most recent rebuild, describing
    /// why it failed. Empty when the last rebuild succeeded.
    /// </summary>
    public IReadOnlyList<string> RebuildFailures => _rebuildFailures.ToArray();

    private readonly ConcurrentBag<string> _rebuildSkipped = new();

    /// <summary>
    /// Damaged pack ranges the most recent rebuild skipped (<c>category/prefix: pack@offset+length: reason</c>).
    /// The rebuild indexed every valid entry around them; objects whose bytes lay in a skipped
    /// range are unreadable and must be re-uploaded.
    /// </summary>
    public IReadOnlyList<string> RebuildSkippedEntries => _rebuildSkipped.ToArray();

    /// <summary>
    /// Degraded buckets and crash repairs reported by this store's bucket handlers. A degraded
    /// bucket refuses GC purge and compaction until an index rebuild of it succeeds.
    /// </summary>
    public StoreIntegrityMonitor Integrity { get; } = new(StoreDiagnostics.CreateLogger<ObjectStore>());

    /// <param name="basePath">Root directory of the store.</param>
    /// <param name="maxOpenHandlers">Upper bound on simultaneously open bucket handlers.</param>
    /// <param name="maxPackSize">
    /// Pack file rotation size. Overridable mainly so tests can exercise rollover and compaction
    /// without writing gigabytes; production has no reason to move off the default.
    /// </param>
    public ObjectStore(string basePath, int maxOpenHandlers = 256, long maxPackSize = DefaultMaxPackSize)
    {
        if (string.IsNullOrEmpty(basePath))
            throw new ArgumentException("Storage directory cannot be null or empty.", nameof(basePath));

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPackSize);

        Directory.CreateDirectory(basePath);
        _basePath = basePath;
        _maxPackSize = maxPackSize;

        // First, before anything is read or written: one process per store. Everything below —
        // and every write this instance will make — assumes it is the only writer.
        _storeLock = StoreLock.Acquire(basePath);

        try
        {
            // Safe only because the lock is held and no bucket handler exists yet (the handler
            // cache is created below): no writer can be mid-write anywhere in this tree, so any
            // temp file present now was stranded by a crash. This is the one point where that
            // holds for the whole store — a bucket opened later could, in principle, race a
            // handler for the same bucket that the LRU cache is still disposing.
            //
            // Release definitions, index logs, segments, bloom filters, degraded and retired
            // markers and rewritten packs all go through DurableFile, so one sweep for its
            // suffix covers them. A temp file is only ever the not-yet-renamed copy; the final
            // file still holds its previous content (or does not exist yet), so deleting the temp
            // can never lose data.
            OrphanTempFilesRemoved = DurableFile.DeleteOrphanTempFiles(basePath)
                                     + IndexedPackFileHandler.DeleteLegacyIndexTempFiles(basePath);

            if (OrphanTempFilesRemoved > 0)
                Integrity.Logger.LogWarning("Store {Store}: removed {Count} temp file(s) left by writes a crash interrupted", basePath, OrphanTempFilesRemoved);
        }
        catch
        {
            _storeLock.Dispose();
            throw;
        }

        _handlerCache = new AsyncLruHandlerCache<HandlerCacheKey>(maxOpenHandlers, CreateHandler);
    }

    private const string ReleasesDirectoryName = "Releases";

    private readonly StoreLock _storeLock;
    private int _disposed;

    /// <summary>The store root this instance was opened on.</summary>
    public string BasePath => _basePath;

    /// <summary>
    /// How many temp files of interrupted durable writes (release definitions, index files,
    /// markers, rewritten packs) were removed when this store was opened. Non-zero means the
    /// previous process died mid-write.
    /// </summary>
    public int OrphanTempFilesRemoved { get; }

    private IndexedPackFileHandler CreateHandler(HandlerCacheKey key)
    {
        return key.Category switch
        {
            "chunks" => new IndexedPackFileHandler(Path.Combine(_basePath, "Chunks", key.Prefix[..2]), "chunks", key.Prefix, _maxPackSize, ComputeHash, Integrity)
            {
                DoomedEntries = DoomedEntriesOf(key)
            },

            "fileDefs" => new IndexedPackFileHandler(Path.Combine(_basePath, "FileDefs", key.Prefix[..2]), "fileDefs", key.Prefix, _maxPackSize, ComputeFileDefHash, Integrity)
            {
                DoomedEntries = DoomedEntriesOf(key)
            },

            _ => throw new NotSupportedException($"Unknown handler category '{key.Category}'.")
        };
    }

    /// <summary>
    /// Index entries a garbage-collection reclaim has condemned, per bucket. Kept here rather than
    /// in the handler so a handler the LRU cache evicts and re-creates mid-reclaim still sees them.
    /// </summary>
    private readonly ConcurrentDictionary<HandlerCacheKey, GcDoomedEntries> _doomedEntries = new();

    private GcDoomedEntries DoomedEntriesOf(HandlerCacheKey key) => _doomedEntries.GetOrAdd(key, static _ => new GcDoomedEntries());

    /// <summary>The condemned entries of a garbage-collection bucket.</summary>
    internal GcDoomedEntries DoomedEntriesOf(GcBucketId bucket) => DoomedEntriesOf(new HandlerCacheKey(CategoryName(bucket.Category), bucket.Prefix));
    
    private ValueTask<HandlerLease> AcquireChunkHandlerAsync(string prefix, CancellationToken ct = default)
        => _handlerCache.AcquireAsync(new HandlerCacheKey("chunks", prefix), ct);

    private ValueTask<HandlerLease> AcquireFileDefHandlerAsync(string prefix, CancellationToken ct = default)
        => _handlerCache.AcquireAsync(new HandlerCacheKey("fileDefs", prefix), ct);

    /// <summary>
    /// Leases the pack-file handler backing a garbage-collection bucket.
    /// </summary>
    internal ValueTask<HandlerLease> AcquireGcHandlerAsync(GcBucketId bucket, CancellationToken ct = default)
        => _handlerCache.AcquireAsync(new HandlerCacheKey(CategoryName(bucket.Category), bucket.Prefix), ct);

    internal static string CategoryName(GcObjectCategory category) => category switch
    {
        GcObjectCategory.Chunk => "chunks",
        GcObjectCategory.FileDefinition => "fileDefs",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GC object category.")
    };

    /// <summary>
    /// Scratch space for garbage-collection runs, deliberately inside the store so it shares the
    /// store's volume and capacity rather than the machine's temp directory.
    /// </summary>
    internal string GcWorkingDirectory => Path.Combine(_basePath, ".gc");

    /// <summary>The number of prefix buckets each category is partitioned into.</summary>
    internal const int PrefixBucketCount = 4096;

    /// <summary>The three-hex-character prefixes, in ascending order.</summary>
    internal static readonly IReadOnlyList<string> Prefixes =
        Enumerable.Range(0, PrefixBucketCount).Select(static i => i.ToString("x3")).ToArray();

    /// <summary>
    /// True when a bucket has at least one pack file. Buckets are created lazily, and on any
    /// store smaller than a few million objects most of the 8192 are empty — skipping them
    /// turns a full-store maintenance sweep from 8192 handler opens into a directory listing.
    /// </summary>
    internal bool BucketHasData(GcBucketId bucket)
    {
        var dir = Path.Combine(_basePath, bucket.Category == GcObjectCategory.Chunk ? "Chunks" : "FileDefs", bucket.Prefix[..2]);
        if (!Directory.Exists(dir))
            return false;

        var namePrefix = $"{CategoryName(bucket.Category)}{bucket.Prefix}";
        return Directory.EnumerateFiles(dir, $"{namePrefix}-*.pack").Any()
               || File.Exists(Path.Combine(dir, $"{namePrefix}.log"))
               || Directory.EnumerateFiles(dir, $"{namePrefix}.seg-*.idx").Any();
    }

    private ObjectStoreGarbageCollector? _garbageCollector;

    /// <summary>
    /// The online garbage collector for this store. See <see cref="IChunkStoreGarbageCollector"/>
    /// for the concurrency rules it upholds.
    /// </summary>
    public IChunkStoreGarbageCollector GarbageCollector
        => _garbageCollector ??= new ObjectStoreGarbageCollector(this);
    
    public async Task<bool> RebuildStorageAsync()
    {
        _rebuildFailures.Clear();
        _rebuildSkipped.Clear();

        // Phase 1: relocate any file-def entries that are in the wrong prefix bucket
        // (can happen when upgrading from the old StorageKey-keyed store to FileHash-keyed).
        await RepackFileDefsAsync(CancellationToken.None).ConfigureAwait(false);

        using var throttler = new SemaphoreSlim(Environment.ProcessorCount);
        var tasks = new List<Task<bool>>(8192);

        for (var i = 0; i < 4096; i++)
        {
            var prefix = i.ToString("x3");
            tasks.Add(RunRebuildAsync("chunks", prefix, throttler));
            tasks.Add(RunRebuildAsync("fileDefs", prefix, throttler));
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.All(static x => x);
    }
    
    /// <summary>
    /// Read-only verification of every bucket (see <see cref="IndexedPackFileHandler.VerifyAsync"/>),
    /// one report per bucket in prefix order, chunks first. Buckets without data report empty.
    /// </summary>
    public async Task VerifyAsync(IProgress<StoreVerifyBucketReport> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        foreach (var category in new[] { GcObjectCategory.Chunk, GcObjectCategory.FileDefinition })
        {
            foreach (var prefix in Prefixes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var bucket = new GcBucketId(category, prefix);
                var name = $"{CategoryName(category)}/{prefix}";

                if (!BucketHasData(bucket))
                {
                    progress.Report(new StoreVerifyBucketReport(name, 0, 0, []));
                    continue;
                }

                StoreVerifyBucketReport report;
                try
                {
                    using var lease = await AcquireGcHandlerAsync(bucket, cancellationToken).ConfigureAwait(false);
                    report = await lease.Handler.VerifyAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    report = new StoreVerifyBucketReport(name, 0, 0,
                        [new StoreVerifyFinding(name, StoreVerifyFindingKinds.UnreadableBucket, null, null, $"{ex.GetType().Name}: {ex.Message}")]);
                }

                progress.Report(report);
            }
        }
    }

    /// <inheritdoc cref="WhyBucketUnavailable(string, string)"/>
    public string? WhyBucketUnavailable(string bucket) => WhyBucketUnavailable(_basePath, bucket);

    /// <summary>
    /// Why the directory holding <paramref name="bucket"/> (<c>chunks/abc</c> or <c>fileDefs/abc</c>)
    /// cannot be trusted right now, or <see langword="null"/> when it can: the store root, the
    /// category directory and the bucket directory must exist, and the bucket directory must not be
    /// empty (its index lives there next to the packs).
    /// </summary>
    /// <remarks>
    /// A read that fails because a pack is missing proves the object lost only while the storage
    /// around it is present. When the directory itself is gone or emptied — an unmounted volume, a
    /// wrong or swapped path, a share that dropped mid-run — every object in it fails the same way,
    /// and acting on that as data loss would strip the catalogue of a whole store.
    /// </remarks>
    internal static string? WhyBucketUnavailable(string basePath, string bucket)
    {
        var slash = bucket.IndexOf('/');
        var prefix = slash < 0 ? "" : bucket[(slash + 1)..];
        var category = slash < 0 ? null : bucket[..slash] switch
        {
            "chunks" => "Chunks",
            "fileDefs" => "FileDefs",
            _ => null
        };

        if (category is null || prefix.Length < 2)
            return $"'{bucket}' is not a bucket of this store";
        if (!Directory.Exists(basePath))
            return $"the store root '{basePath}' does not exist";

        var categoryPath = Path.Combine(basePath, category);
        if (!Directory.Exists(categoryPath))
            return $"the store directory '{categoryPath}' does not exist";

        var bucketPath = Path.Combine(categoryPath, prefix[..2]);
        if (!Directory.Exists(bucketPath))
            return $"the bucket directory '{bucketPath}' does not exist";
        if (!Directory.EnumerateFileSystemEntries(bucketPath).Any())
            return $"the bucket directory '{bucketPath}' is empty";

        return null;
    }

    /// <summary>Whether the chunk index resolves <paramref name="hashHex"/>; reads no pack bytes.</summary>
    public async Task<bool> ContainsChunkAsync(string hashHex)
    {
        using var lease = await AcquireChunkHandlerAsync(hashHex[..3]).ConfigureAwait(false);
        return await lease.Handler.ContainsAsync(Hash32.FromHexString(hashHex)).ConfigureAwait(false);
    }

    /// <summary>
    /// The chunks among <paramref name="hashes"/> the store cannot serve, decided from the index
    /// and pack file lengths alone — no pack entry is read (see
    /// <see cref="IndexedPackFileHandler.FindNotStoredAsync"/>). Lookups are grouped by bucket, so
    /// each bucket handler is leased once per call, and buckets are visited in parallel.
    /// </summary>
    /// <remarks>
    /// The lookups themselves take microseconds; what costs is opening a bucket that is not in the
    /// handler cache (loading its index, validating its append-pack tail). A release of tens of
    /// thousands of chunks touches nearly all 4096 chunk buckets, far more than the cache holds,
    /// so the opens dominate and are spread over the cores.
    /// </remarks>
    public Task<IReadOnlyList<Hash32>> FindChunksNotStoredAsync(IEnumerable<Hash32> hashes, CancellationToken ct = default)
        => FindNotStoredAsync(hashes, AcquireChunkHandlerAsync, ct);

    /// <summary>The file-definition counterpart of <see cref="FindChunksNotStoredAsync"/>.</summary>
    public Task<IReadOnlyList<Hash32>> FindFileDefinitionsNotStoredAsync(IEnumerable<Hash32> hashes, CancellationToken ct = default)
        => FindNotStoredAsync(hashes, AcquireFileDefHandlerAsync, ct);

    private async Task<IReadOnlyList<Hash32>> FindNotStoredAsync(
        IEnumerable<Hash32> hashes, Func<string, CancellationToken, ValueTask<HandlerLease>> acquire, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hashes);

        var buckets = hashes.Distinct().GroupBy(static h => h.ToHexString()[..3], StringComparer.Ordinal).ToList();
        var notStored = new ConcurrentBag<Hash32>();

        await Parallel.ForEachAsync(buckets,
            new ParallelOptions { MaxDegreeOfParallelism = LookupParallelism, CancellationToken = ct },
            async (bucket, token) =>
            {
                using var lease = await acquire(bucket.Key, token).ConfigureAwait(false);
                foreach (var hash in await lease.Handler.FindNotStoredAsync(bucket, token).ConfigureAwait(false))
                    notStored.Add(hash);
            }).ConfigureAwait(false);

        return notStored.ToList();
    }

    private static int LookupParallelism => Math.Clamp(Environment.ProcessorCount, 2, 16);

    public async Task<bool> RebuildStorageWithProgressAsync(IProgress<bool> progress, CancellationToken cancellationToken)
    {
        _rebuildFailures.Clear();
        _rebuildSkipped.Clear();

        // Phase 1: relocate any file-def entries that are in the wrong prefix bucket.
        // Progress is not reported for this phase (it is a prerequisite scan, not a per-bucket step).
        await RepackFileDefsAsync(cancellationToken).ConfigureAwait(false);

        using var throttler = new SemaphoreSlim(Environment.ProcessorCount);
        var allSucceeded = true;

        for (var i = 0; i < 4096; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var prefix = i.ToString("x3");

            // Run both categories for this prefix before advancing, so progress is per-prefix-pair
            var chunkOk = await RunRebuildAsync("chunks", prefix, throttler).ConfigureAwait(false);
            progress.Report(chunkOk);
            if (!chunkOk) allSucceeded = false;

            cancellationToken.ThrowIfCancellationRequested();

            var fileDefOk = await RunRebuildAsync("fileDefs", prefix, throttler).ConfigureAwait(false);
            progress.Report(fileDefOk);
            if (!fileDefOk) allSucceeded = false;
        }

        return allSucceeded;
    }

    /// <summary>
    /// Scans every FileDef prefix bucket for entries that are stored under the wrong prefix
    /// (i.e. keyed by the old <c>StorageKey = BLAKE3(record blob)</c> instead of the current
    /// <c>FileHash = BLAKE3(file bytes)</c>) and migrates them to the correct bucket.
    ///
    /// <para>
    /// For each misrouted entry the method:
    /// <list type="number">
    ///   <item>Writes the blob into the correct bucket (using <see cref="WriteFileDefinitionAsync"/>,
    ///         which is idempotent — a no-op if already present).</item>
    ///   <item>Rewrites the source bucket's pack files, dropping the now-relocated entry.</item>
    /// </list>
    /// </para>
    /// <para>
    /// This is safe to run against a live store because:
    /// <list type="bullet">
    ///   <item>Every entry is written to the target bucket <em>before</em> it is removed
    ///         from the source bucket, so no data is ever lost.</item>
    ///   <item>The method is idempotent: re-running it on an already-migrated store is a no-op.</item>
    /// </list>
    /// </para>
    /// </summary>
    private async Task RepackFileDefsAsync(CancellationToken cancellationToken)
    {
        var fileDefsRoot = Path.Combine(_basePath, "FileDefs");
        if (!Directory.Exists(fileDefsRoot))
            return;

        using var throttler = new SemaphoreSlim(Math.Max(1, Environment.ProcessorCount / 2));

        // Pass 1 — for each bucket, identify misrouted entries and write them to the correct bucket.
        // Collect the set of source prefixes that had at least one misrouted entry (need pack rewrite).
        var dirtyPrefixes = new ConcurrentBag<string>();

        var scanTasks = new List<Task>(4096);
        for (var i = 0; i < 4096; i++)
        {
            var prefix = i.ToString("x3");
            scanTasks.Add(ScanAndRelocateAsync(prefix));
        }

        await Task.WhenAll(scanTasks).ConfigureAwait(false);

        // Pass 2 — for each dirty source bucket, rewrite its pack files, filtering out
        // entries that now belong to a different prefix.
        var rewriteTasks = dirtyPrefixes
            .Distinct(StringComparer.Ordinal)
            .Select(RewriteBucketAsync)
            .ToList();

        await Task.WhenAll(rewriteTasks).ConfigureAwait(false);

        return;

        async Task ScanAndRelocateAsync(string sourcePrefx)
        {
            await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bucketDir = Path.Combine(fileDefsRoot, sourcePrefx[..2]);
                var pattern = $"fileDefs{sourcePrefx}-*.pack";

                if (!Directory.Exists(bucketDir))
                    return;

                var packFiles = Directory.EnumerateFiles(bucketDir, pattern).ToArray();
                if (packFiles.Length == 0)
                    return;

                foreach (var packFile in packFiles)
                {
                    // Tolerant scan: a torn tail or a rotted entry in one FileDef pack must not
                    // abort the whole store rebuild before any bucket has been re-indexed.
                    using var handle = File.OpenHandle(packFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                    var packLength = RandomAccess.GetLength(handle);

                    await foreach (var entry in PackFileEntry.ScanAsync(handle, 0, packLength, decompress: true, cancellationToken).ConfigureAwait(false))
                    {
                        if (!entry.IsValid)
                            continue; // reported by the bucket's own index rebuild

                        Hash32 fileHash;
                        try
                        {
                            fileHash = FileDefinitionRecord.Deserialize(entry.Data).FileHash;
                        }
                        catch
                        {
                            // Corrupt or unreadable entry — leave it for RebuildIndexFile to handle.
                            continue;
                        }

                        var correctPrefix = fileHash.ToHexString()[..3];
                        if (string.Equals(correctPrefix, sourcePrefx, StringComparison.Ordinal))
                            continue; // Already in the right bucket.

                        // Write to the correct bucket (idempotent).
                        await WriteFileDefinitionAsync(entry.Data.AsMemory()).ConfigureAwait(false);
                        dirtyPrefixes.Add(sourcePrefx);
                    }
                }
            }
            finally
            {
                throttler.Release();
            }
        }

        async Task RewriteBucketAsync(string sourcePrefx)
        {
            await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var lease = await _handlerCache
                    .AcquireAsync(new HandlerCacheKey("fileDefs", sourcePrefx), cancellationToken)
                    .ConfigureAwait(false);

                // Drop any entry whose FileHash prefix no longer matches this bucket.
                await lease.Handler.RebuildPackFilesAsync(blob =>
                {
                    try
                    {
                        var fh = FileDefinitionRecord.Deserialize(blob).FileHash;
                        return string.Equals(fh.ToHexString()[..3], sourcePrefx, StringComparison.Ordinal);
                    }
                    catch
                    {
                        return true; // Keep corrupt entries for RebuildIndexFile to surface.
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                throttler.Release();
            }
        }
    }

    private async Task<bool> RunRebuildAsync(string category, string prefix, SemaphoreSlim throttler)
    {
        await throttler.WaitAsync().ConfigureAwait(false);
        try
        {
            using var lease = await _handlerCache.AcquireAsync(new HandlerCacheKey(category, prefix)).ConfigureAwait(false);
            var ok = await lease.Handler.RebuildIndexFile().ConfigureAwait(false);

            foreach (var skipped in lease.Handler.LastRebuildSkipped)
                _rebuildSkipped.Add($"{category}/{prefix}: {skipped}");

            if (ok)
                return true;

            _rebuildFailures.Add(DescribeRebuildFailure(category, prefix, lease.Handler.LastRebuildError));
            return false;
        }
        finally
        {
            throttler.Release();
        }
    }

    /// <summary>
    /// Turns a bucket rebuild failure into an operator-readable line. A FileDef
    /// bucket that still holds pre-LSM payloads fails on the record magic check,
    /// which says nothing useful on its own — name the actual remedy instead.
    /// </summary>
    private static string DescribeRebuildFailure(string category, string prefix, Exception? error)
    {
        if (category == "fileDefs" && error is InvalidDataException or NotSupportedException)
        {
            return $"{category}/{prefix}: pack entries are not FileDefinitionRecords " +
                   $"({error.Message}). This store predates the self-describing file-definition " +
                   "format; run BinStash.StoreMigration against it to convert the FileDef packs.";
        }

        return $"{category}/{prefix}: {error?.Message ?? "rebuild failed with no reported error."}";
    }

    /// <summary>
    /// Stores a chunk, deduplicating on its BLAKE3 hash.
    /// </summary>
    /// <returns>
    /// Whether the chunk's bytes were newly appended, and the physical size of its pack entry.
    /// The size is reported for an existing chunk too, so a caller can reconcile a database
    /// catalogue that has fallen behind the store — see
    /// <see cref="Indexing.IndexedPackFileHandler.WriteIndexedDataAsync"/>.
    /// </returns>
    public async Task<(bool WasNew, int Length)> WriteChunkAsync(ReadOnlyMemory<byte> chunkData)
    {
        var hash = ComputeHash(chunkData.Span);
        var stringHash = hash.ToHexString();
        var prefix = stringHash[..3];
        
        using var lease = await AcquireChunkHandlerAsync(prefix).ConfigureAwait(false);
        return await lease.Handler.WriteIndexedDataAsync(hash, chunkData).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a chunk and verifies that its bytes hash to <paramref name="hash"/>.
    /// </summary>
    /// <remarks>
    /// The pack entry's own checksum only proves the entry is intact, not that it is the entry
    /// that was asked for: an index entry pointing at another chunk's (intact) entry would
    /// otherwise serve that chunk's bytes without any error. Hashing the decompressed bytes
    /// closes that gap end to end. It is done after the lease is released, so the bucket
    /// handler is not held while hashing.
    /// </remarks>
    /// <exception cref="ContentIntegrityException">The stored bytes do not hash to <paramref name="hash"/>.</exception>
    public async Task<byte[]> ReadChunkAsync(string hash)
    {
        var expected = Hash32.FromHexString(hash);
        var prefix = hash[..3];

        byte[] data;
        using (var lease = await AcquireChunkHandlerAsync(prefix).ConfigureAwait(false))
            data = await lease.Handler.ReadIndexedDataAsync(expected).ConfigureAwait(false);

        var actual = ComputeHash(data);
        if (actual != expected)
        {
            throw new ContentIntegrityException(ContentObjectKind.Chunk, expected, actual,
                $"Chunk {expected.ToHexString()} failed content verification: the stored bytes " +
                $"({data.Length} bytes) hash to {actual.ToHexString()}. The index entry points at the wrong " +
                $"data or the stored entry is corrupt (store '{_basePath}').");
        }

        return data;
    }

    /// <summary>
    /// Stores a serialised <see cref="FileDefinition.FileDefinitionRecord"/> blob in the
    /// file-definition pack store.  The index key is the <c>FileHash</c> embedded inside
    /// the record (BLAKE3 of the original file bytes), enabling direct content-addressed
    /// lookup without a DB round-trip to translate ContentHash → StorageKey.
    /// </summary>
    /// <param name="blob">
    /// Pre-serialised <c>FileDefinitionRecord</c> bytes (produced by
    /// <c>FileDefinitionRecord.Serialize()</c>).
    /// </param>
    /// <returns>
    /// The file hash (BLAKE3 of original file content), whether the blob was newly appended,
    /// and the physical size of its pack entry (reported for an existing entry as well).
    /// </returns>
    public async Task<(Hash32 FileHash, bool WasNew, int BytesWritten)> WriteFileDefinitionAsync(ReadOnlyMemory<byte> blob)
    {
        var fileHash = FileDefinitionRecord.Deserialize(blob.Span).FileHash;
        var prefix   = fileHash.ToHexString()[..3];
        using var lease = await AcquireFileDefHandlerAsync(prefix).ConfigureAwait(false);
        var (wasNew, written) = await lease.Handler.WriteIndexedDataAsync(fileHash, blob).ConfigureAwait(false);
        return (fileHash, wasNew, written);
    }

    /// <summary>
    /// Replaces the stored file definition for the file <paramref name="blob"/> describes with
    /// <paramref name="blob"/>, even though the stored one is an intact entry.
    /// </summary>
    /// <remarks>
    /// Only for a caller that has proven the stored definition does not reassemble to its file
    /// and that <paramref name="blob"/> does (the ingest paths do both before calling this). A
    /// damaged entry needs no such proof: <see cref="WriteFileDefinitionAsync"/> repairs it.
    /// </remarks>
    /// <returns>Whether a new entry was written (identical bytes are not stored twice).</returns>
    public async Task<bool> ReplaceFileDefinitionAsync(ReadOnlyMemory<byte> blob, string reason)
    {
        var fileHash = FileDefinitionRecord.Deserialize(blob.Span).FileHash;
        using var lease = await AcquireFileDefHandlerAsync(fileHash.ToHexString()[..3]).ConfigureAwait(false);
        return await lease.Handler.ReplaceIndexedDataAsync(fileHash, blob, reason).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieves the raw <c>FileDefinitionRecord</c> blob by its file-content hash
    /// (BLAKE3 of the original file bytes).
    /// </summary>
    /// <remarks>
    /// The record carries the file hash it describes, which is also its index key; a record whose
    /// embedded hash differs from the one requested is another file's definition (a misdirected
    /// index entry) and is rejected rather than returned. This cannot prove the chunk list itself
    /// is right — that is checked when the file is reassembled and hashed.
    /// </remarks>
    /// <exception cref="ContentIntegrityException">The stored record describes a different file.</exception>
    public async Task<byte[]> ReadFileDefinitionBlobAsync(Hash32 fileHash)
    {
        var prefix = fileHash.ToHexString()[..3];

        byte[] blob;
        using (var lease = await AcquireFileDefHandlerAsync(prefix).ConfigureAwait(false))
            blob = await lease.Handler.ReadIndexedDataAsync(fileHash).ConfigureAwait(false);

        var embedded = FileDefinitionRecord.Deserialize(blob).FileHash;
        if (embedded != fileHash)
        {
            throw new ContentIntegrityException(ContentObjectKind.FileDefinition, fileHash, embedded,
                $"File definition {fileHash.ToHexString()} failed content verification: the stored record " +
                $"describes file {embedded.ToHexString()} instead (store '{_basePath}').");
        }

        return blob;
    }

    // Keep the string-key overload for convenience (used by LocalFolderChunkStoreStorage).
    public Task<byte[]> ReadFileDefinitionBlobAsync(string fileHashHex)
        => ReadFileDefinitionBlobAsync(Hash32.FromHexString(fileHashHex));

    /// <summary>
    /// Stores a release definition under its content address, BLAKE3 of its bytes.
    /// </summary>
    /// <remarks>
    /// Durable on return (temp file, fsync, atomic rename, directory fsync — see
    /// <see cref="DurableFile"/>). Callers commit the release row naming this hash only after
    /// this returns: a row committed ahead of a definition still in the OS write-back cache is
    /// exactly what a power loss turns into a release with no definition.
    /// </remarks>
    /// <returns>The content address (lower-case hex) the definition was stored under.</returns>
    public async Task<string> WriteReleasePackageAsync(ReadOnlyMemory<byte> releasePackageData, CancellationToken ct = default)
    {
        var hash = ComputeHash(releasePackageData.Span).ToHexString();
        await DurableFile.WriteAsync(ReleasePackagePath(hash), releasePackageData, ct).ConfigureAwait(false);
        return hash;
    }

    /// <summary>
    /// Reads a release definition and verifies it against its content address.
    /// </summary>
    /// <exception cref="ReleasePackageIntegrityException">
    /// The bytes on disk do not hash to <paramref name="hash"/>. A definition is a dense binary
    /// format in which most single-bit flips still decode into a different, valid-looking
    /// release, so an unverified read would serve wrong paths, lengths or hashes silently.
    /// </exception>
    public async Task<byte[]> ReadReleasePackageAsync(string hash)
    {
        var folder = Path.Join(_basePath, ReleasesDirectoryName, hash[..3]);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(folder);
        var filePath = Path.Join(folder, $"{hash}.rdef");
        if (!File.Exists(filePath))
            throw new FileNotFoundException(filePath);

        var data = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
        VerifyReleasePackage(hash, data, filePath);
        return data;
    }

    /// <summary>
    /// Checks <paramref name="data"/> against the content address it was requested by.
    /// </summary>
    /// <remarks>
    /// Every definition this store has written since it switched to BLAKE3 (July 2025) is named
    /// by BLAKE3 of its bytes, and the release row records the same value, so this protects
    /// every existing file without a format change. Definitions written before that switch were
    /// named by SHA-256; they are accepted when SHA-256 matches instead, so such a store stays
    /// readable.
    /// </remarks>
    internal static void VerifyReleasePackage(string expectedHash, ReadOnlySpan<byte> data, string pathForError)
    {
        var actual = ComputeHash(data).ToHexString();
        if (string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
            return;

        var legacy = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        if (string.Equals(legacy, expectedHash, StringComparison.OrdinalIgnoreCase))
            return;

        throw new ReleasePackageIntegrityException(expectedHash, actual, pathForError);
    }

    private string ReleasePackagePath(string hash)
        => Path.Join(_basePath, ReleasesDirectoryName, hash[..3], $"{hash}.rdef");
    
    /// <summary>
    /// Enumerates every stored release package. Streams the directory rather than materialising
    /// it: a long-lived store holds one file per release ever published.
    /// </summary>
    internal async IAsyncEnumerable<GcReleasePackageRef> EnumerateReleasePackagesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var root = Path.Join(_basePath, "Releases");
        if (!Directory.Exists(root))
            yield break;

        foreach (var path in Directory.EnumerateFiles(root, "*.rdef", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();

            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 64)
                continue;

            FileInfo info;
            try { info = new FileInfo(path); }
            catch { continue; }

            if (!info.Exists)
                continue;

            yield return new GcReleasePackageRef(name, info.Length, info.LastWriteTimeUtc);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<bool> DeleteReleasePackageAsync(string hash)
    {
        var folder = Path.Join(_basePath, "Releases", hash[..3]);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(folder);
        var filePath = Path.Join(folder, $"{hash}.rdef");
        if (!File.Exists(filePath))
            throw new FileNotFoundException(filePath);
        File.Delete(filePath);
        return Task.FromResult(true);
    }
    
    private static Hash32 ComputeHash(ReadOnlySpan<byte> data)
    {
        var hash = Hasher.Hash(data);
        return new Hash32(hash.AsSpan());
    }

    /// <summary>
    /// Hash function used for the file-definition category index.
    /// Extracts the <c>FileHash</c> field from the embedded <see cref="FileDefinitionRecord"/>
    /// so that the pack-store index is keyed by file-content identity.
    /// </summary>
    private static Hash32 ComputeFileDefHash(ReadOnlySpan<byte> data)
        => FileDefinitionRecord.Deserialize(data).FileHash;
    
    public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync()
    {
        long chunkPackBytes = 0;
        long fileDefinitionPackBytes = 0;
        long releasePackageBytes = 0;
        long indexBytes = 0;

        var chunkPackFileCount = 0;
        var fileDefinitionPackFileCount = 0;
        var releasePackageFileCount = 0;
        var indexFileCount = 0;

        if (Directory.Exists(_basePath))
        {
            foreach (var filePath in Directory.EnumerateFiles(_basePath, "*", SearchOption.AllDirectories))
            {
                var fileInfo = new FileInfo(filePath);
                var fileName = fileInfo.Name;
                var normalizedPath = filePath.Replace('\\', '/');

                // LSM-tree index files: sorted segment indexes (.seg-NNN.idx),
                // bloom filter sidecars (.seg-NNN.bloom), and Tier-0 append logs (.log).
                if (fileName.EndsWith(".idx", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".bloom", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                {
                    indexBytes += fileInfo.Length;
                    indexFileCount++;
                    continue;
                }

                if (fileName.EndsWith(".rdef", StringComparison.OrdinalIgnoreCase))
                {
                    releasePackageBytes += fileInfo.Length;
                    releasePackageFileCount++;
                    continue;
                }

                if (fileName.EndsWith(".pack", StringComparison.OrdinalIgnoreCase))
                {
                    if (normalizedPath.Contains("/Chunks/", StringComparison.OrdinalIgnoreCase))
                    {
                        chunkPackBytes += fileInfo.Length;
                        chunkPackFileCount++;
                    }
                    else if (normalizedPath.Contains("/FileDefs/", StringComparison.OrdinalIgnoreCase))
                    {
                        fileDefinitionPackBytes += fileInfo.Length;
                        fileDefinitionPackFileCount++;
                    }
                }
            }
        }

        var (volumeTotalBytes, volumeFreeBytes) = GetVolumeSpace();

        var result = new ChunkStorePhysicalStats
        {
            ChunkPackBytes = chunkPackBytes,
            FileDefinitionPackBytes = fileDefinitionPackBytes,
            ReleasePackageBytes = releasePackageBytes,
            IndexBytes = indexBytes,
            PhysicalBytesTotal = chunkPackBytes + fileDefinitionPackBytes + releasePackageBytes + indexBytes,

            ChunkPackFileCount = chunkPackFileCount,
            FileDefinitionPackFileCount = fileDefinitionPackFileCount,
            ReleasePackageFileCount = releasePackageFileCount,
            IndexFileCount = indexFileCount,

            VolumeTotalBytes = volumeTotalBytes,
            VolumeFreeBytes = volumeFreeBytes
        };

        return Task.FromResult(result);
    }
    
    /// <summary>
    /// Total and available bytes of the volume the store actually sits on.
    /// </summary>
    /// <remarks>
    /// Resolved by longest matching mount point rather than by path root. A store is very often
    /// on its own mount — the live instance keeps it on a separate 24 GB volume while the root
    /// filesystem is 16 GB — and <see cref="Path.GetPathRoot"/> answers "/" on Unix for every
    /// path, so rooting the lookup there reports an unrelated filesystem. Anything deciding how
    /// much room it has to work in would then be reading the wrong number entirely.
    /// </remarks>
    internal (long TotalBytes, long FreeBytes) GetVolumeSpace()
    {
        var full = Path.GetFullPath(_basePath);

        DriveInfo? best = null;
        var bestLength = -1;

        foreach (var drive in DriveInfo.GetDrives())
        {
            string mount;
            try
            {
                if (!drive.IsReady)
                    continue;

                mount = drive.RootDirectory.FullName;
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            // Compare on a path boundary, or a mount at /opt/bin would claim a store in
            // /opt/binstash and report the wrong filesystem's free space.
            if (!IsUnder(full, mount) || mount.Length <= bestLength)
                continue;

            best = drive;
            bestLength = mount.Length;
        }

        try
        {
            return best is null ? (0, 0) : (best.TotalSize, best.AvailableFreeSpace);
        }
        catch (IOException)
        {
            return (0, 0);
        }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="mount"/> or sits beneath it.</summary>
    private static bool IsUnder(string path, string mount)
    {
        if (!path.StartsWith(mount, StringComparison.Ordinal))
            return false;

        if (path.Length == mount.Length)
            return true;

        // A mount point that already ends in a separator (a drive root, "/") needs no further
        // boundary; anything else must be followed by one.
        return mount.EndsWith(Path.DirectorySeparatorChar) || path[mount.Length] == Path.DirectorySeparatorChar;
    }

    private const int StatsConcurrency = 32;

    /// <summary>
    /// Returns chunk storage statistics by reading only segment file headers
    /// (8 bytes per file) and the log file size — no handler open required.
    /// At 4096 buckets × ~8 bytes = 32 KB of I/O maximum.
    /// </summary>
    public async Task<StorageStatistics> GetStatisticsAsync()
    {
        using var throttler = new SemaphoreSlim(StatsConcurrency, StatsConcurrency);

        var tasks = new Task<(string prefix, int chunks, int files)>[4096];

        for (var i = 0; i < 4096; i++)
        {
            var prefix = i.ToString("x3");
            tasks[i] = CollectPrefixStatsLightAsync(prefix, throttler);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var stats        = new StorageStatistics();
        var prefixCounts = new Dictionary<string, int>(4096);

        foreach (var (prefix, chunks, files) in results)
        {
            stats.TotalChunks += chunks;
            stats.TotalFiles  += files;
            prefixCounts[prefix] = chunks;
        }

        stats.PrefixChunkCounts = prefixCounts;
        return stats;
    }

    /// <summary>
    /// Lightweight prefix stats: counts chunk entries by reading 8-byte
    /// segment headers and the byte length of the log file (which is a
    /// conservative upper bound on log entry count, exact only when the
    /// log contains fixed-size records — here we use file length / minimum
    /// varint record size as an approximation, or 0 if the log is absent).
    ///
    /// For an exact log count without opening a handler, we read the log
    /// file via a dedicated counter that replays only hash bytes.
    /// </summary>
    private async Task<(string prefix, int chunks, int files)>
        CollectPrefixStatsLightAsync(string prefix, SemaphoreSlim throttler)
    {
        await throttler.WaitAsync().ConfigureAwait(false);
        try
        {
            var bucketDir = Path.Combine(_basePath, "Chunks", prefix[..2]);

            if (!Directory.Exists(bucketDir))
                return (prefix, 0, 0);

            // 1. Sum entry counts from all segment headers (8 bytes per file)
            var segCount = 0;
            var dataPrefix  = $"chunks{prefix}";
            foreach (var segPath in Directory.EnumerateFiles(bucketDir, $"{dataPrefix}.seg-*.idx"))
                segCount += SortedIndexSegment.ReadEntryCountFromHeader(segPath);

            // 2. Count log entries (replay hash reads without loading a handler)
            var logPath   = Path.Combine(bucketDir, $"{dataPrefix}.log");
            var logCount  = CountLogEntries(logPath);

            // 3. Count pack files
            var packFiles   = Directory.EnumerateFiles(bucketDir, $"{dataPrefix}-*.pack").Count();

            return (prefix, segCount + logCount, packFiles);
        }
        finally
        {
            throttler.Release();
        }
    }

    /// <summary>
    /// Counts entries in an append log by scanning hash bytes (32 bytes per
    /// entry) and skipping the variable-length varint fields.
    /// Returns 0 if the log does not exist or is corrupt.
    /// </summary>
    private static int CountLogEntries(string logPath)
    {
        if (!File.Exists(logPath))
            return 0;

        try
        {
            using var fs     = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            using var reader = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);

            var count = 0;
            while (fs.Position < fs.Length)
            {
                var hashBytes = reader.ReadBytes(32);
                if (hashBytes.Length < 32)
                    break;

                // Skip the three varint fields (fileNo, offset, length)
                SkipVarInt(reader);
                SkipVarInt(reader);
                SkipVarInt(reader);

                count++;
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static void SkipVarInt(BinaryReader reader)
    {
        // A varint ends at the first byte with the high bit clear.
        for (var i = 0; i < 10; i++)
        {
            var b = reader.ReadByte();
            if ((b & 0x80) == 0)
                return;
        }
        // Malformed — stop gracefully
    }
    
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // A disposed store must not be handed out again by the process-wide cache: it would
        // have no handlers and, more importantly, no lock.
        ObjectStoreManager.Forget(this);

        try
        {
            await _handlerCache.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // Last: the lock covers every write the handlers might still flush on dispose.
            _storeLock.Dispose();
        }
    }
}