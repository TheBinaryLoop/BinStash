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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BinStash.Infrastructure.Storage;

/// <summary>
/// Process-wide logging hook for the storage layer.
///
/// <para>
/// Object stores are created through <see cref="ObjectStoreManager"/>, a static cache outside
/// dependency injection, so they cannot take an <see cref="ILogger"/> through a constructor.
/// The host sets <see cref="LoggerFactory"/> once at startup; until then (and in tests that do
/// not care) everything logs to <see cref="NullLoggerFactory"/>.
/// </para>
/// </summary>
public static class StoreDiagnostics
{
    private static ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    /// <summary>The factory storage components create their loggers from.</summary>
    public static ILoggerFactory LoggerFactory
    {
        get => Volatile.Read(ref _loggerFactory);
        set => Volatile.Write(ref _loggerFactory, value ?? NullLoggerFactory.Instance);
    }

    /// <summary>
    /// A logger from <see cref="LoggerFactory"/>, or a no-op logger once the host that supplied the
    /// factory has been disposed (an in-process test host, or a store outliving a host restart).
    /// Storage must keep working without logging rather than fail to open.
    /// </summary>
    internal static ILogger CreateLogger<T>()
    {
        try
        {
            return LoggerFactory.CreateLogger<T>();
        }
        catch (ObjectDisposedException)
        {
            return NullLogger<T>.Instance;
        }
    }

    /// <summary><see cref="CreateLogger{T}"/> for a static class, which cannot be a type argument.</summary>
    internal static ILogger CreateLogger(string categoryName)
    {
        try
        {
            return LoggerFactory.CreateLogger(categoryName);
        }
        catch (ObjectDisposedException)
        {
            return NullLogger.Instance;
        }
    }
}

/// <summary>
/// Store-wide record of integrity problems found by the bucket handlers: buckets whose index
/// is known to be incomplete ("degraded") and repairs applied to crash-damaged files.
///
/// <para>
/// A bucket is degraded when part of its index could not be loaded or had to be discarded.
/// Its reads still serve whatever the loaded index can resolve, but every operation that
/// deletes data on the strength of "the index does not reference it" — pack purge, compaction,
/// LSM segment merges — is refused for it, because an incomplete index makes live data look
/// like garbage. The state is sticky: only a successful index rebuild of the bucket clears it.
/// </para>
/// </summary>
public sealed class StoreIntegrityMonitor
{
    private const int MaxRecentRepairs = 100;

    private readonly ConcurrentDictionary<string, string> _degraded = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _recentRepairs = new();
    private long _repairCount;

    internal StoreIntegrityMonitor(ILogger logger) => Logger = logger;

    internal ILogger Logger { get; }

    /// <summary>Degraded buckets (<c>category/prefix</c>) and the reason each was flagged.</summary>
    public IReadOnlyDictionary<string, string> DegradedBuckets => new Dictionary<string, string>(_degraded, StringComparer.Ordinal);

    /// <summary>Number of crash repairs (truncations, re-indexed entries) applied since the store was opened.</summary>
    public long RepairCount => Interlocked.Read(ref _repairCount);

    /// <summary>The most recent repairs, oldest first, capped at 100.</summary>
    public IReadOnlyList<string> RecentRepairs => _recentRepairs.ToArray();

    internal bool IsDegraded(string bucket) => _degraded.ContainsKey(bucket);

    private readonly ConcurrentDictionary<string, byte> _detectionsLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Log level for a load-time detection: Warning the first time this process sees it, Debug
    /// afterwards. A pending repair is re-detected every time the bucket's handler is reloaded
    /// (LRU eviction), which on a read-heavy store would otherwise repeat the same warning
    /// hundreds of times before the first write makes it durable.
    /// </summary>
    internal LogLevel DetectionLevel(string bucket, string detection)
        => _detectionsLogged.TryAdd($"{bucket}|{detection}", 0) ? LogLevel.Warning : LogLevel.Debug;

    internal void ReportDegraded(string bucket, string reason)
    {
        var isNew = true;
        _degraded.AddOrUpdate(bucket, reason, (_, existing) =>
        {
            isNew = !existing.Contains(reason, StringComparison.Ordinal);
            return isNew ? $"{existing}; {reason}" : existing;
        });

        // Re-detected on every reload of the bucket's handler; say it loudly once.
        if (!isNew)
            return;

        Logger.LogError(
            "Chunk-store bucket {Bucket} is DEGRADED: {Reason}. Reads continue from the part of the index that loaded; " +
            "pack purge, compaction and segment merges are refused for this bucket until an index rebuild succeeds.",
            bucket, reason);
    }

    internal void ClearDegraded(string bucket)
    {
        if (_degraded.TryRemove(bucket, out var reason))
            Logger.LogWarning("Chunk-store bucket {Bucket} is no longer degraded after a successful index rebuild (was: {Reason})", bucket, reason);
    }

    internal void ReportRepair(string bucket, string description)
    {
        Interlocked.Increment(ref _repairCount);
        _recentRepairs.Enqueue($"{DateTimeOffset.UtcNow:O} {bucket}: {description}");
        while (_recentRepairs.Count > MaxRecentRepairs)
        {
            if (!_recentRepairs.TryDequeue(out _))
                break;
        }

        Logger.LogWarning("Chunk-store crash repair in bucket {Bucket}: {Repair}", bucket, description);
    }
}
