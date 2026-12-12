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
using BinStash.Core.Serialization.Utils;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Storage.Durability;
using BinStash.Infrastructure.Storage.Packing;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace BinStash.Infrastructure.Storage.Indexing;

/// <summary>
/// Per-prefix chunk/file-definition pack-file handler with a three-tier,
/// LSM-tree-inspired index.
///
/// <para>
/// <strong>Tier 0 — append log (<c>index.log</c>):</strong>
/// New entries are appended to a binary log file using the same varint-encoded
/// format as the old monolithic <c>.idx</c> file.  All log entries are also
/// kept in the hot <c>_logDict</c> dictionary for O(1) in-memory deduplication.
/// When the log reaches <see cref="LogFlushThreshold"/> entries it is flushed
/// to an immutable sorted segment and the log file is truncated.
/// </para>
///
/// <para>
/// <strong>Tier 1+ — sorted segments (<c>seg-NNN.idx</c>):</strong>
/// Immutable fixed-width sorted files enabling O(log n) binary search via
/// memory-mapped I/O with zero heap allocation on the hot path.  Each segment
/// has a paired bloom filter (<c>seg-NNN.bloom</c>) for fast probabilistic
/// membership testing before the binary search.
/// </para>
///
/// <para>
/// <strong>Compaction:</strong>
/// After every log flush the handler checks whether any compaction is
/// warranted (size-tiered: 16 level-N segments → 1 level-(N+1) segment) and
/// runs the merge under the write lock.
/// </para>
///
/// <para>
/// <strong>Graceful degradation at small scale:</strong>
/// For deployments with fewer than <see cref="LogFlushThreshold"/> chunks per
/// prefix bucket the log never flushes, no segment files are created, and
/// behavior is identical to the original implementation.
/// </para>
/// </summary>
internal sealed class IndexedPackFileHandler : IDisposable
{
    // -----------------------------------------------------------------------
    // Tunables

    /// <summary>
    /// Number of log entries that trigger a flush to a sorted segment.
    /// At 1 B total chunks / 4096 buckets ≈ 244 K chunks/bucket, this means
    /// ~60 flushes per bucket at steady state.
    /// </summary>
    private const int LogFlushThreshold = 4096;

    private const int CompactionFanIn = 16; // 16 level-N segs → 1 level-(N+1) seg

    /// <summary>
    /// How long a replaced <see cref="SortedIndexSegment"/> is kept mapped after it has been
    /// swapped out of <see cref="_segments"/>.
    ///
    /// <para>
    /// Reads resolve against a lock-free snapshot of the segment list, so a reader can still be
    /// inside <see cref="SortedIndexSegment.TryFind"/> on a segment the write path has already
    /// replaced. Disposing that segment immediately unmaps the view underneath the reader.
    /// The segment's <em>file</em> may be deleted at once (both platforms keep an open mapping
    /// alive across unlink); only the managed disposal has to wait. A lookup takes microseconds,
    /// so a minute is many orders of magnitude of headroom.
    /// </para>
    /// </summary>
    private static readonly TimeSpan SegmentDisposalGrace = TimeSpan.FromSeconds(60);

    /// <summary>Filename suffix marking a pack file that copy-forward compaction has superseded.</summary>
    internal const string RetiredMarkerSuffix = ".retired";

    /// <summary>
    /// Filename suffix marking a pack file that will never be appended to again (sealed).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>&lt;category&gt;&lt;prefix&gt;-&lt;N&gt;.sealed</c> next to <c>&lt;category&gt;&lt;prefix&gt;-&lt;N&gt;.pack</c>. Its
    /// presence is the whole signal; the content (a UTC timestamp) is informational. It is written
    /// through <see cref="DurableFile"/> (temp file, flush, atomic rename, directory flush) when a
    /// pack stops being the append target: when it fills up and the bucket rolls over, when a
    /// collection seals it so it can be compacted, and before a compaction output is published.
    /// A bucket opened later adopts the highest live pack <em>without</em> a marker as its append
    /// target (<see cref="AdoptableAppendPack"/>), so a sealed pack is never appended to again,
    /// whatever its number. That is what lets a seal's successor take the lowest free number.
    /// </para>
    /// <para>
    /// Fail-safe rules. A marker is written before the successor exists, so a crash in between
    /// leaves a sealed pack and no append target, and the next append allocates one. A crash before
    /// the marker is durable leaves the pack unsealed, as if the seal never happened. When in doubt
    /// a pack is treated as sealed: a marker is never removed from a live pack. A marker whose pack
    /// is gone (a crash between writing an output's marker and publishing the output) keeps its
    /// number out of the allocator until the purge removes it. A store written before markers
    /// existed has none: it adopts its highest live pack as before, and that pack is sealed when it
    /// fills up or a collection seals it.
    /// </para>
    /// </remarks>
    internal const string SealedMarkerSuffix = ".sealed";

    /// <summary>Filename suffix of a compaction output that has not been published yet.</summary>
    internal const string CompactionTempSuffix = ".packtmp";

    /// <summary>
    /// Temp names the previous atomic-write helper used for index files: the final name plus a
    /// fixed <c>.tmp</c>. Each is only ever the not-yet-renamed copy of a file that is derived
    /// from the packs, so one left by a crash holds nothing the store needs.
    /// </summary>
    /// <remarks>
    /// Deliberately not <c>*.pack.tmp</c>: the old pack rewrite deleted the pack <em>before</em>
    /// renaming its temp file over it, so after a crash in between that temp file is the only
    /// copy of the data. Those are left alone.
    /// </remarks>
    private static readonly string[] LegacyIndexTempSuffixes = [".log.tmp", ".idx.tmp", ".bloom.tmp", DegradedMarkerSuffix + ".tmp"];

    /// <summary>
    /// Deletes index temp files the previous atomic-write helper left under the store's
    /// <c>Chunks</c> and <c>FileDefs</c> trees. Same precondition as
    /// <see cref="DurableFile.DeleteOrphanTempFiles"/>: only while the store lock is held and no
    /// bucket handler is open.
    /// </summary>
    /// <returns>The number of files removed.</returns>
    internal static int DeleteLegacyIndexTempFiles(string storeRoot)
    {
        var removed = 0;
        foreach (var category in new[] { "Chunks", "FileDefs" })
        {
            var root = Path.Combine(storeRoot, category);
            if (!Directory.Exists(root))
                continue;

            foreach (var path in Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories))
            {
                if (!LegacyIndexTempSuffixes.Any(s => path.EndsWith(s, StringComparison.Ordinal)))
                    continue;

                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Harmless where it is; the next open tries again.
                }
            }
        }

        return removed;
    }

    // -----------------------------------------------------------------------
    // Identityf

    private readonly long _maxPackFileSize;
    private readonly string _directory;
    private readonly string _logFilePath;
    private readonly string _dataFilePrefix;
    private readonly string _indexFilePrefix; // same as _dataFilePrefix — used as a name prefix for all index files
    private readonly Func<ReadOnlySpan<byte>, Hash32> _computeHash;
    private readonly string _bucketName;
    private readonly StoreIntegrityMonitor _monitor;

    // -----------------------------------------------------------------------
    // Crash recovery and degraded state

    /// <summary>Repairs detected at load that must be made durable before the next append.</summary>
    private readonly PendingRepairState _pending = new();

    /// <summary>Why this bucket's index is known to be incomplete. Lock on the list itself.</summary>
    private readonly List<string> _degradedReasons = [];

    /// <summary>Segment files present on disk that are not part of <see cref="_segments"/>.</summary>
    private readonly ConcurrentDictionary<string, byte> _unloadedSegments = new(StringComparer.Ordinal);

    /// <summary>Index-log records dropped at load because their bytes are not a valid entry: location, reason, beyond end of pack.</summary>
    private readonly ConcurrentDictionary<Hash32, (string Location, string Problem, bool BeyondEnd)> _droppedAtLoad = new();

    /// <summary>When a read miss last re-checked the segment files on disk (ticks).</summary>
    private long _lastSegmentRecheckTicks;

    // -----------------------------------------------------------------------
    // Initialization guard

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialIndexLoadDone;

    // -----------------------------------------------------------------------
    // Write serialization

    /// <summary>
    /// Serializes all write-path mutations: appends, log flush, compaction.
    /// Reads are entirely lock-free against the volatile snapshot fields.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // -----------------------------------------------------------------------
    // Tier 0: hot dictionary + append log

    /// <summary>
    /// In-memory mirror of the current append log.  Lock-free reads.
    /// Written only under <see cref="_writeLock"/> or during initialization.
    /// </summary>
    private ConcurrentDictionary<Hash32, IndexEntry> _logDict = new();

    private int _logEntryCount;

    private FileStream? _logAppendStream;
    private BinaryWriter? _logWriter;

    // -----------------------------------------------------------------------
    // Tier 1+: sorted segments

    /// <summary>
    /// Segments ordered newest-first.  Volatile for lock-free reads.
    /// Written only under <see cref="_writeLock"/> or during initialization.
    /// </summary>
    private volatile SegmentList _segments = SegmentList.Empty;

    // -----------------------------------------------------------------------
    // Pack file append state

    private int _currentFileNumber = int.MinValue;
    private FileStream? _currentStream;
    private long _currentStreamLength;

    /// <summary>
    /// Highest pack file number this handler has handed out, or <see cref="int.MinValue"/> when
    /// no number has been allocated yet.
    ///
    /// <para>
    /// Both the append path (rollover at 4 GiB) and compaction need fresh pack numbers, and they
    /// run concurrently by design — compaction streams bytes without holding the write lock.
    /// Routing every allocation through <see cref="AllocatePackFileNumberUnderLock"/> and this
    /// single counter is what stops the two from ever picking the same number and interleaving
    /// their writes into one file.
    /// </para>
    /// </summary>
    /// <summary>
    /// Numbers handed out but whose pack file does not exist yet. Compaction allocates its
    /// output number, then spends the whole streaming phase writing to a temp file, so without
    /// this a second allocation in that window would hand out the same number again.
    /// </summary>
    private readonly HashSet<int> _reservedFileNumbers = [];

    // -----------------------------------------------------------------------
    // Deferred segment disposal

    /// <summary>
    /// Segments swapped out of <see cref="_segments"/> that are not safe to unmap yet.
    /// Drained opportunistically; see <see cref="SegmentDisposalGrace"/>.
    /// </summary>
    private readonly ConcurrentQueue<(SortedIndexSegment Segment, long DueTicks)> _retiredSegments = new();

    // -----------------------------------------------------------------------
    // LRU cache integration

    // Combined state field: encodes both the active-lease count and the
    // dispose-requested flag in a single int so that TryMarkForDispose and
    // TryAcquireLease are mutually exclusive without a separate lock.
    //
    // Layout:
    //   int.MinValue  (0x80000000) = dispose sentinel; no leases may be acquired
    //   0 .. int.MaxValue           = number of active leases (dispose not requested)
    //
    // TryAcquireLease: spins until it can CAS _state from N → N+1 where N >= 0.
    // TryMarkForDispose: CAS _state from exactly 0 → int.MinValue (idle → disposed).
    // ReleaseLease: Interlocked.Decrement.
    // IsIdle: _state == 0.
    private int _state; // 0 = idle; >0 = active leases; int.MinValue = dispose requested
    private bool _disposed;

    // -----------------------------------------------------------------------
    // Garbage collection

    /// <summary>
    /// Index entries of this bucket a garbage-collection reclaim has condemned. Owned by the store
    /// so it outlives this handler instance; null for a handler opened outside a store.
    /// </summary>
    internal Gc.GcDoomedEntries? DoomedEntries { get; init; }

    /// <summary>
    /// True when <paramref name="entry"/> is the location a reclaim is about to drop. Such an
    /// entry is absent for every "is it already stored?" decision (audit F09): deduplicating
    /// against it would leave the caller believing in bytes that are about to go.
    /// </summary>
    private bool IsDoomed(Hash32 hash, IndexEntry entry)
        => DoomedEntries is { } doomed && doomed.IsDoomed(hash, entry.FileNo, entry.Offset);

    /// <summary>Why a doomed entry is replaced by a write; never reported as a repair.</summary>
    private const string BeingReclaimedProblem = "it is being reclaimed by garbage collection";

    // -----------------------------------------------------------------------
    // Constructor

    public IndexedPackFileHandler(string directoryPath, string dataFileName, string prefix, long maxPackFileSize, Func<ReadOnlySpan<byte>, Hash32> computeHash)
        : this(directoryPath, dataFileName, prefix, maxPackFileSize, computeHash, monitor: null)
    {
    }

    internal IndexedPackFileHandler(string directoryPath, string dataFileName, string prefix, long maxPackFileSize, Func<ReadOnlySpan<byte>, Hash32> computeHash, StoreIntegrityMonitor? monitor)
    {
        _maxPackFileSize = maxPackFileSize;
        _computeHash     = computeHash ?? throw new ArgumentNullException(nameof(computeHash));

        Directory.CreateDirectory(directoryPath);

        _directory       = directoryPath;
        _dataFilePrefix  = Path.Combine(directoryPath, $"{dataFileName}{prefix}");
        _indexFilePrefix = _dataFilePrefix; // segment/log files are named <dataFilePrefix>.seg-NNN.idx etc.
        _logFilePath     = _indexFilePrefix + ".log";
        _bucketName      = $"{dataFileName}/{prefix}";
        _monitor         = monitor ?? new StoreIntegrityMonitor(StoreDiagnostics.CreateLogger<IndexedPackFileHandler>());
    }

    // -----------------------------------------------------------------------
    // Initialization
    //
    // Opening a bucket validates what a crash can leave behind, in two strictly separated steps.
    //
    // DETECTION happens here, at load, and only ever changes the in-memory view: a torn or
    // garbage tail of the index log is not parsed into the index, log records that point at
    // bytes which are not a valid entry are dropped, and valid pack entries that were appended
    // but never logged are re-indexed. Nothing on disk changes, so a read-only caller (a read,
    // the verify job) never modifies the store.
    //
    // REPAIR happens under the write lock immediately before the first operation that would
    // append to the log or the pack (see ApplyPendingRepairsUnderLockAsync), in the only safe
    // order: persist the degraded marker if information is being discarded, rewrite the log so it
    // no longer references anything beyond the valid pack end, and only then truncate the pack's
    // torn tail. Appending after a torn log record is what made later records unreadable after
    // the next restart; appending after a torn pack tail is what made the bucket un-rebuildable.

    private async Task EnsureIndexLoadedAsync()
    {
        if (_initialIndexLoadDone)
            return;

        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialIndexLoadDone)
                return;

            _segments = await LoadExistingSegmentsAsync().ConfigureAwait(false);

            var marker = TryReadDegradedMarker();
            if (marker is not null)
                MarkDegraded($"degraded marker present ({marker.Trim()})", persist: false);

            var packLengths = SnapshotPackLengths();
            _logDict = await LoadLogDictAsync(packLengths).ConfigureAwait(false);

            try
            {
                await ValidateAppendPackTailAsync(packLengths, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Could not read the append pack right now. That is not evidence of damage, so
                // nothing is dropped or truncated; the check is simply repeated under the write
                // lock before anything is appended.
                Logger.LogWarning(ex, "Bucket {Bucket}: could not validate the append pack tail at load; will retry before the next append", _bucketName);
                _pending.TailValidationOutstanding = true;
            }

            _logEntryCount = _logDict.Count;
            _initialIndexLoadDone = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private ILogger Logger => _monitor.Logger;

    /// <summary>Attempts at opening a segment before it is declared unloadable.</summary>
    private const int SegmentLoadAttempts = 3;

    private async Task<SegmentList> LoadExistingSegmentsAsync()
    {
        var segFiles = OrderNewestFirst(EnumerateSegmentFiles(), static f => f).ToArray();

        if (segFiles.Length == 0)
            return SegmentList.Empty;

        var entries = new List<SegmentEntry>(segFiles.Length);
        foreach (var path in segFiles)
        {
            var loaded = await TryLoadSegmentAsync(path).ConfigureAwait(false);
            if (loaded is not null)
                entries.Add(loaded);
        }

        return new SegmentList(entries.ToArray());
    }

    /// <summary>
    /// Orders segments newest-first, which is the order lookups must consult them in.
    /// </summary>
    /// <remarks>
    /// A hash can be indexed more than once: a re-upload that repairs a damaged entry appends a
    /// fresh copy and indexes it again (see <see cref="WriteIndexedDataAsync"/>), and only the
    /// newest entry is right. The file name alone does not give that order — sorted as text,
    /// <c>seg-1NN</c> comes before <c>seg-0NN</c> — so it is derived from how segments are made:
    /// a log flush writes level 0, and compaction folds the <em>oldest</em> segments of a level
    /// into the next one. Every level-0 segment is therefore newer than every level-1 segment,
    /// and so on; within a level a higher sequence number is newer. A publish (rebuild, GC)
    /// replaces all segments with one, which keeps that true.
    /// </remarks>
    private static IEnumerable<T> OrderNewestFirst<T>(IEnumerable<T> items, Func<T, string> pathOf)
        => items
            .OrderBy(item => SortedIndexSegment.GetLevel(Path.GetFileName(pathOf(item))))
            .ThenByDescending(item => SegmentSequence(pathOf(item)))
            .ThenByDescending(item => pathOf(item), StringComparer.Ordinal);

    /// <summary>The sequence number of a segment within its level (<c>chunks000.seg-012</c> → 12).</summary>
    private static int SegmentSequence(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dotSeg = name.IndexOf(".seg-", StringComparison.Ordinal);
        var start = dotSeg >= 0 ? dotSeg + 6 : name.StartsWith("seg-", StringComparison.Ordinal) ? 5 : -1;
        return start > 0 && start < name.Length && int.TryParse(name.AsSpan(start), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : -1;
    }

    private IEnumerable<string> EnumerateSegmentFiles()
        => Directory.EnumerateFiles(_directory, Path.GetFileName(_indexFilePrefix) + ".seg-*.idx")
            .Where(static f => f.EndsWith(".idx", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Loads one segment, retrying transient I/O failures. A segment that still cannot be
    /// loaded marks the bucket degraded — silently skipping it is what let a GC purge delete live
    /// packs (audit F05/F06): every object it indexed would look unreferenced.
    /// </summary>
    private async Task<SegmentEntry?> TryLoadSegmentAsync(string path)
    {
        Exception? lastError = null;

        for (var attempt = 1; attempt <= SegmentLoadAttempts; attempt++)
        {
            try
            {
                var segment = new SortedIndexSegment(path);
                _unloadedSegments.TryRemove(path, out _);
                return new SegmentEntry(path, segment, TryLoadBloom(path));
            }
            catch (FileNotFoundException)
            {
                // Deleted between enumeration and open (a concurrent publish in another
                // process would be F16 territory); nothing to load.
                return null;
            }
            catch (InvalidDataException ex)
            {
                // Corrupt content does not get better by retrying.
                lastError = ex;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sharing violations from antivirus or backup agents are typically gone within
                // milliseconds.
                lastError = ex;
                if (attempt < SegmentLoadAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
            }
        }

        // Reported once per segment, not on every retry a read miss triggers.
        if (!_unloadedSegments.TryAdd(path, 0))
            return null;

        MarkDegraded($"index segment {Path.GetFileName(path)} could not be loaded ({lastError?.GetType().Name}: {lastError?.Message})", persist: false);
        return null;
    }

    /// <summary>
    /// The bloom filter is only an accelerator, so a damaged one must not take its segment down
    /// with it: without a filter every lookup simply binary-searches the segment.
    /// </summary>
    private PackIndexBloomFilter? TryLoadBloom(string segmentPath)
    {
        var bloomPath = Path.ChangeExtension(segmentPath, ".bloom");
        if (!File.Exists(bloomPath))
            return null;

        try
        {
            return PackIndexBloomFilter.Deserialize(File.ReadAllBytes(bloomPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Logger.LogWarning(ex, "Bucket {Bucket}: bloom filter {Bloom} could not be loaded; its segment is searched without it", _bucketName, Path.GetFileName(bloomPath));
            return null;
        }
    }

    /// <summary>Lengths of every pack file in the bucket, retired ones included.</summary>
    private Dictionary<int, long> SnapshotPackLengths()
    {
        var lengths = new Dictionary<int, long>();
        foreach (var fileNo in EnumeratePackFileNumbers(includeRetired: true))
        {
            var info = new FileInfo(PackFilePath(fileNo));
            if (info.Exists)
                lengths[fileNo] = info.Length;
        }

        return lengths;
    }

    /// <summary>Upper bound on the encoded size of one log record: hash + three zig-zag varints.</summary>
    private const int MaxLogRecordSize = 32 + 5 + 10 + 5;

    private async Task<ConcurrentDictionary<Hash32, IndexEntry>> LoadLogDictAsync(IReadOnlyDictionary<int, long> packLengths)
    {
        var map = new ConcurrentDictionary<Hash32, IndexEntry>();

        var bytes = await ReadLogBytesAsync().ConfigureAwait(false);
        if (bytes.Length == 0)
            return map;

        var parse = IndexLogParser.Parse(bytes, packLengths, HeaderSizeOfPackEntry);
        foreach (var (hash, entry) in parse.Records)
            map[hash] = entry;

        if (parse.ValidLength == bytes.Length)
            return map;

        // Everything from the first invalid record on is excluded from the index. Records after a
        // torn one cannot be trusted: without a record checksum a misaligned parse produces
        // plausible-looking garbage (the audit saw an entry pointing at "-773720.pack").
        var dropped = bytes.Length - parse.ValidLength;
        var appendPack = AdoptableAppendPack(packLengths.Keys.Where(n => !File.Exists(RetiredMarkerPath(n))));
        var benign = IndexLogParser.IsBenignTail(bytes.AsSpan((int)parse.ValidLength), appendPack, packLengths.GetValueOrDefault(appendPack), HeaderSizeOfPackEntry);

        if (parse.Rejected is { } rejected && !map.ContainsKey(rejected.Hash))
        {
            var (hash, entry) = rejected;
            var beyondEnd = !packLengths.TryGetValue(entry.FileNo, out var len) || entry.Offset + entry.Length > len;
            _droppedAtLoad[hash] = ($"{Path.GetFileName(PackFilePath(entry.FileNo))}@{entry.Offset}+{entry.Length}", parse.Problem ?? "invalid record", beyondEnd);
        }

        _pending.RewriteLog = true;
        _pending.Descriptions.Add(
            $"index log {Path.GetFileName(_logFilePath)}: discarded {dropped} byte(s) after offset {parse.ValidLength} ({parse.Problem})");

        if (benign)
        {
            Logger.Log(_monitor.DetectionLevel(_bucketName, "torn-log"), 
                "Bucket {Bucket}: index log {Log} has a torn tail — {Problem}. {Dropped} byte(s) after offset {Offset} are excluded and will be truncated before the next append",
                _bucketName, Path.GetFileName(_logFilePath), parse.Problem, dropped, parse.ValidLength);
        }
        else
        {
            // More than a torn final record was lost, and it may have indexed sealed packs that
            // nothing else references any more. Until a rebuild re-derives the index from the
            // packs, nothing may be deleted on the strength of this index — and that has to
            // survive the repair, which erases the evidence.
            var reason = $"index log {Path.GetFileName(_logFilePath)} was damaged before its tail: {parse.Problem}; {dropped} byte(s) after offset {parse.ValidLength} could not be parsed";
            MarkDegraded(reason, persist: true);
        }

        return map;
    }

    private async Task<byte[]> ReadLogBytesAsync()
    {
        const int attempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(_logFilePath))
                    return [];

                await using var fs = new FileStream(_logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                var buffer = new byte[fs.Length];
                await fs.ReadExactlyAsync(buffer).ConfigureAwait(false);
                return buffer;
            }
            catch (FileNotFoundException)
            {
                return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                // An unreadable log is not an empty log. Retrying covers sharing violations; if
                // it keeps failing the load fails loudly rather than hiding every logged object.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
            }
        }
    }

    private const int HeaderSizeOfPackEntry = PackFileEntry.EntryHeaderSize;

    /// <summary>
    /// Validates the tail of the pack the next append will go to, starting at the end of the
    /// last indexed entry: log records whose bytes are not a valid entry are dropped, valid
    /// entries that were written but never indexed (crash between the pack append and the log
    /// append) are re-indexed, and a trailing range that holds no valid entry is scheduled for
    /// truncation. Changes only the in-memory index; see <see cref="ApplyPendingRepairsUnderLockAsync"/>.
    /// </summary>
    private async Task ValidateAppendPackTailAsync(IReadOnlyDictionary<int, long> packLengths, CancellationToken ct)
    {
        _pending.TailValidationOutstanding = false;

        var appendPack = AdoptableAppendPack(packLengths.Keys.Where(n => !File.Exists(RetiredMarkerPath(n))));
        if (appendPack == int.MinValue)
            return;

        var packPath = PackFilePath(appendPack);

        using var handle = File.OpenHandle(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        var packLength = RandomAccess.GetLength(handle);

        // 1. The scan must start at a verified entry boundary. The newest log records in this
        //    pack are the last things appended; walk them newest-first and drop any whose bytes
        //    are not the valid entry the record describes (the pack lost them, or never had them).
        long start = -1;
        foreach (var (hash, entry) in _logDict.Where(kv => kv.Value.FileNo == appendPack).OrderByDescending(static kv => kv.Value.Offset).ToArray())
        {
            var probe = entry.Offset >= 0 && entry.Offset + entry.Length <= packLength
                ? await PackFileEntry.ProbeAtAsync(handle, entry.Offset, packLength, decompress: false, ct).ConfigureAwait(false)
                : PackEntryProbe.Invalid("record points beyond the end of the pack");

            if (probe.IsValid && probe.Length == entry.Length)
            {
                start = entry.Offset + entry.Length;
                break;
            }

            _logDict.TryRemove(hash, out _);
            _droppedAtLoad[hash] = ($"{Path.GetFileName(packPath)}@{entry.Offset}+{entry.Length}", probe.Problem ?? "length mismatch", entry.Offset + entry.Length > packLength);
            _pending.RewriteLog = true;
            _pending.Descriptions.Add($"dropped index-log record for {hash.ToHexString()} at {Path.GetFileName(packPath)}@{entry.Offset}+{entry.Length}: {probe.Problem ?? "length mismatch"}");
            Logger.LogError(
                "Bucket {Bucket}: index-log record for {Hash} points at {Pack}@{Offset} (+{Length}) but the bytes there are not that entry ({Problem}); the record is dropped and the object must be re-uploaded",
                _bucketName, hash.ToHexString(), Path.GetFileName(packPath), entry.Offset, entry.Length, probe.Problem ?? "length mismatch");
        }

        if (start < 0)
        {
            if (!_unloadedSegments.IsEmpty)
            {
                // The end of the indexed region may live in the segment that failed to load;
                // scanning from an earlier point would only cost time, but guessing is not
                // worth it on a bucket that already needs a rebuild.
                Logger.LogWarning("Bucket {Bucket}: append-pack tail not validated because an index segment is unavailable", _bucketName);
                return;
            }

            var segmentEnd = MaxIndexedEndInSegments(appendPack);
            if (segmentEnd is { } last)
            {
                var probe = last.Offset + last.Length <= packLength
                    ? await PackFileEntry.ProbeAtAsync(handle, last.Offset, packLength, decompress: false, ct).ConfigureAwait(false)
                    : PackEntryProbe.Invalid("segment entry points beyond the end of the pack");

                if (!probe.IsValid || probe.Length != last.Length)
                {
                    // A segment entry cannot be dropped in place. Leave the pack alone; reads of
                    // that object fail loudly and the verify job and a rebuild will report it.
                    Logger.LogError(
                        "Bucket {Bucket}: the last indexed entry of {Pack} (@{Offset}+{Length}) is not valid ({Problem}); tail not repaired — run a verify and rebuild",
                        _bucketName, Path.GetFileName(packPath), last.Offset, last.Length, probe.Problem ?? "length mismatch");
                    return;
                }

                start = last.Offset + last.Length;
            }
            else
            {
                start = 0;
            }
        }

        if (start >= packLength)
            return;

        // 2. Walk everything after the last indexed entry.
        PackScanItem? trailing = null;
        var recovered = 0;

        await foreach (var item in PackFileEntry.ScanAsync(handle, start, packLength, decompress: true, ct).ConfigureAwait(false))
        {
            trailing = item;

            if (!item.IsValid)
            {
                Logger.Log(_monitor.DetectionLevel(_bucketName, "unreadable-tail"), 
                    "Bucket {Bucket}: {Pack} has {Length} unreadable byte(s) at offset {Offset} after the last indexed entry ({Problem})",
                    _bucketName, Path.GetFileName(packPath), item.Length, item.Offset, item.Problem);
                continue;
            }

            Hash32 hash;
            try
            {
                hash = _computeHash(item.Data);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or EndOfStreamException or ArgumentException)
            {
                // Valid pack bytes this category cannot key (a pre-LSM file definition). Never
                // truncated — they are valid — just not indexable here.
                Logger.LogWarning("Bucket {Bucket}: unindexed entry {Pack}@{Offset} cannot be keyed ({Error}); left in place", _bucketName, Path.GetFileName(packPath), item.Offset, ex.Message);
                continue;
            }

            if (TryFindInIndex(hash, out _))
                continue;

            _logDict[hash] = new IndexEntry(appendPack, item.Offset, (int)item.Length);
            recovered++;
        }

        if (recovered > 0)
        {
            _pending.RewriteLog = true;
            _pending.Descriptions.Add($"re-indexed {recovered} valid entr{(recovered == 1 ? "y" : "ies")} found after the last indexed entry of {Path.GetFileName(packPath)}");
            Logger.Log(_monitor.DetectionLevel(_bucketName, "reindexed"), "Bucket {Bucket}: re-indexed {Count} valid entries of {Pack} that had been written but never logged", _bucketName, recovered, Path.GetFileName(packPath));
        }

        // 3. Only a trailing range holding no valid entry is torn tail. Damage followed by valid
        //    entries is mid-pack damage: those entries must stay where they are.
        if (trailing is { IsValid: false } torn)
        {
            _pending.PackFileNo = appendPack;
            _pending.PackExpectedLength = packLength;
            _pending.PackTruncateTo = torn.Offset;
            _pending.Descriptions.Add($"{Path.GetFileName(packPath)}: torn tail of {torn.Length} byte(s) at offset {torn.Offset} ({torn.Problem}) to be truncated");
            Logger.Log(_monitor.DetectionLevel(_bucketName, "torn-pack"), 
                "Bucket {Bucket}: {Pack} has a torn tail of {Length} byte(s) at offset {Offset} ({Problem}); it will be truncated before the next append",
                _bucketName, Path.GetFileName(packPath), torn.Length, torn.Offset, torn.Problem);
        }
    }

    /// <summary>The indexed entry of <paramref name="fileNo"/> with the highest offset among the loaded segments.</summary>
    private IndexEntry? MaxIndexedEndInSegments(int fileNo)
    {
        IndexEntry? best = null;
        foreach (var seg in _segments.Entries)
        {
            foreach (var (_, entry) in seg.Segment.ReadAllEntries())
            {
                if (entry.FileNo == fileNo && (best is null || entry.Offset > best.Value.Offset))
                    best = entry;
            }
        }

        return best;
    }

    /// <summary>
    /// Makes the repairs detected at load durable. Must run under <see cref="_writeLock"/>
    /// before anything is appended to the log or the append pack.
    /// </summary>
    private async Task ApplyPendingRepairsUnderLockAsync()
    {
        if (!_pending.HasWork)
            return;

        if (_pending.TailValidationOutstanding)
        {
            // Throws if the pack is still unreadable, failing the write rather than appending
            // after a tail nobody has looked at.
            await ValidateAppendPackTailAsync(SnapshotPackLengths(), CancellationToken.None).ConfigureAwait(false);
            _logEntryCount = _logDict.Count;
        }

        // 1. Information is about to be discarded: record that the index is incomplete first,
        //    so a crash part-way through cannot leave a quietly "healthy" bucket behind.
        if (_pending.PersistDegradedReason is { } reason)
        {
            await WriteDegradedMarkerAsync(reason).ConfigureAwait(false);
            _pending.PersistDegradedReason = null;
        }

        // 2. Rewrite the log from the validated in-memory view, so it can never reference bytes
        //    beyond the valid pack end that the next append will reuse.
        if (_pending.RewriteLog)
        {
            CloseLogAppendStream();
            await RewriteLogFromMemoryAsync().ConfigureAwait(false);
            _pending.RewriteLog = false;
        }

        // 3. Only now cut the torn pack tail.
        if (_pending.PackFileNo >= 0)
        {
            TruncatePackTail(_pending.PackFileNo, _pending.PackExpectedLength, _pending.PackTruncateTo);
            _pending.PackFileNo = -1;
        }

        foreach (var description in _pending.Descriptions)
            _monitor.ReportRepair(_bucketName, description);

        _pending.Descriptions.Clear();
    }

    private async Task RewriteLogFromMemoryAsync()
    {
        using var buffer = new MemoryStream(_logDict.Count * 45);
        await using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var (hash, entry) in _logDict.OrderBy(static kv => kv.Value.FileNo).ThenBy(static kv => kv.Value.Offset))
                WriteLogRecord(writer, hash, entry.FileNo, entry.Offset, entry.Length);
        }

        var before = File.Exists(_logFilePath) ? new FileInfo(_logFilePath).Length : 0;
        // Durable before the pack tail is cut (step 3 of the repair): a rewritten log that a power
        // loss could still undo would again reference bytes the truncation removed.
        var bytes = buffer.ToArray();
        await RetryIoAsync(() => DurableFile.WriteAsync(_logFilePath, bytes)).ConfigureAwait(false);

        Logger.LogWarning("Bucket {Bucket}: rewrote index log {Log} ({Before} -> {After} bytes, {Records} records)",
            _bucketName, Path.GetFileName(_logFilePath), before, buffer.Length, _logDict.Count);
    }

    private void TruncatePackTail(int fileNo, long expectedLength, long truncateTo)
    {
        if (_currentFileNumber == fileNo && _currentStream is not null)
        {
            _currentStream.Dispose();
            _currentStream = null;
        }

        var path = PackFilePath(fileNo);
        using var fs = OpenWithRetry(path);

        if (fs.Length != expectedLength)
        {
            // Someone else changed the file since it was validated; the observation is stale and
            // acting on it could cut real data.
            Logger.LogError(
                "Bucket {Bucket}: not truncating {Pack}: its length changed from {Expected} to {Actual} bytes since it was validated",
                _bucketName, Path.GetFileName(path), expectedLength, fs.Length);
            return;
        }

        fs.SetLength(truncateTo);
        fs.Flush(flushToDisk: true);

        Logger.LogWarning("Bucket {Bucket}: truncated torn tail of {Pack} from {Before} to {After} bytes ({Removed} bytes removed)",
            _bucketName, Path.GetFileName(path), expectedLength, truncateTo, expectedLength - truncateTo);
    }

    /// <summary>Opens a pack for truncation, riding out the brief sharing violations antivirus scanners cause.</summary>
    private static FileStream OpenWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    private static async Task RetryIoAsync(Func<Task> action)
    {
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt)).ConfigureAwait(false);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Degraded state

    private string DegradedMarkerPath => _indexFilePrefix + DegradedMarkerSuffix;

    /// <summary>Filename suffix of the marker that persists a bucket's degraded state across restarts.</summary>
    internal const string DegradedMarkerSuffix = ".degraded";

    /// <summary>
    /// Whether this bucket's index is known to be incomplete. Destructive operations that rely
    /// on "unreferenced means garbage" are refused while it is.
    /// </summary>
    public bool IsDegraded
    {
        get
        {
            lock (_degradedReasons)
            {
                if (_degradedReasons.Count > 0)
                    return true;
            }

            return _monitor.IsDegraded(_bucketName);
        }
    }

    /// <summary>Why this bucket is degraded; empty when it is not.</summary>
    public IReadOnlyList<string> DegradedReasons
    {
        get
        {
            lock (_degradedReasons)
                return _degradedReasons.ToArray();
        }
    }

    private void MarkDegraded(string reason, bool persist)
    {
        lock (_degradedReasons)
        {
            if (!_degradedReasons.Contains(reason))
                _degradedReasons.Add(reason);
        }

        if (persist)
            _pending.PersistDegradedReason = reason;

        _monitor.ReportDegraded(_bucketName, reason);
    }

    private string? TryReadDegradedMarker()
    {
        try
        {
            return File.Exists(DegradedMarkerPath) ? File.ReadAllText(DegradedMarkerPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cannot tell — assume the worst.
            return $"marker unreadable: {ex.Message}";
        }
    }

    private async Task WriteDegradedMarkerAsync(string reason)
    {
        var text = $"{DateTimeOffset.UtcNow:O} {reason}{Environment.NewLine}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        await RetryIoAsync(() => DurableFile.WriteAsync(DegradedMarkerPath, bytes)).ConfigureAwait(false);
    }

    private void ClearDegradedAfterRebuild()
    {
        lock (_degradedReasons)
            _degradedReasons.Clear();

        _unloadedSegments.Clear();
        _pending.PersistDegradedReason = null;
        TryDeleteFile(DegradedMarkerPath);
        _monitor.ClearDegraded(_bucketName);
    }

    /// <summary>Minimum interval between two segment re-checks triggered by read misses.</summary>
    private static readonly TimeSpan SegmentRecheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Called on a read miss: picks up segment files that exist on disk but are not loaded —
    /// one that failed to load (a transient antivirus or backup-agent lock), or one that was not
    /// visible when the bucket was opened. Without this, such a segment's objects stayed
    /// unreadable for as long as the handler lived (audit E12), even after the file was fine.
    /// </summary>
    /// <returns><see langword="true"/> when at least one segment was added.</returns>
    /// <remarks>
    /// Late segments are appended <em>behind</em> every loaded one, so they can only answer
    /// lookups nothing else answers — a stale leftover can never shadow a current entry. The
    /// bucket stays degraded: its index was incomplete for a while, and only a rebuild proves
    /// it is whole again. Rate-limited because a miss is also what an unknown hash looks like.
    /// </remarks>
    private async Task<bool> RecheckSegmentFilesAsync()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastSegmentRecheckTicks);
        if (now - last < SegmentRecheckInterval.Ticks || Interlocked.CompareExchange(ref _lastSegmentRecheckTicks, now, last) != last)
            return false;

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var loaded = _segments.Entries.Select(static e => e.SegmentPath).ToHashSet(StringComparer.Ordinal);
            var added = new List<SegmentEntry>();

            foreach (var path in EnumerateSegmentFiles().Where(p => !loaded.Contains(p)).OrderByDescending(static p => p, StringComparer.Ordinal))
            {
                var failedBefore = _unloadedSegments.ContainsKey(path);
                var entry = await TryLoadSegmentAsync(path).ConfigureAwait(false);
                if (entry is null)
                    continue;

                added.Add(entry);
                Logger.LogWarning("Bucket {Bucket}: index segment {Segment} loaded late after a read miss ({Count} entries)", _bucketName, Path.GetFileName(path), entry.Segment.EntryCount);

                if (!failedBefore)
                    MarkDegraded($"index segment {Path.GetFileName(path)} was not visible when the bucket was opened", persist: false);
            }

            if (added.Count == 0)
                return false;

            _segments = new SegmentList([.. _segments.Entries, .. added]);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Turns a lookup miss into an <see cref="IncompleteIndexException"/> while a segment file of
    /// this bucket exists but is not loaded: the object may be in it, so the miss must not read as
    /// "not stored" to anything that acts on a loss.
    /// </summary>
    private void ThrowIfIndexIncomplete(Hash32 hash)
    {
        if (_unloadedSegments.IsEmpty)
            return;

        throw new IncompleteIndexException(
            $"No data with index {hash.ToHexString()} in the loaded part of bucket {_bucketName}'s index; " +
            $"{_unloadedSegments.Count} index segment(s) of the bucket could not be loaded ({string.Join(", ", _unloadedSegments.Keys.Select(Path.GetFileName))}). " +
            "The object may be stored; retry, or run an index rebuild if this persists.");
    }

    private string RefusalReason()
    {
        var reasons = DegradedReasons;
        return reasons.Count > 0 ? string.Join("; ", reasons) : "bucket flagged degraded earlier in this process";
    }

    // -----------------------------------------------------------------------
    // Append log I/O

    private void EnsureLogAppendStreamOpen()
    {
        if (_logAppendStream is not null && _logWriter is not null)
            return;

        _logAppendStream?.Dispose();
        _logWriter?.Dispose();

        _logAppendStream = new FileStream(
            _logFilePath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous);

        _logWriter = new BinaryWriter(_logAppendStream, System.Text.Encoding.UTF8, leaveOpen: true);
    }

    private static void WriteLogRecord(BinaryWriter writer, Hash32 hash, int fileNo, long offset, int length)
        => IndexLogParser.WriteRecord(writer, hash, fileNo, offset, length);

    private void AppendLogEntry(Hash32 hash, int fileNo, long offset, int length)
    {
        EnsureLogAppendStreamOpen();

        WriteLogRecord(_logWriter!, hash, fileNo, offset, length);
        _logWriter!.Flush();
        _logAppendStream!.Flush(flushToDisk: true);
    }

    private void CloseLogAppendStream()
    {
        _logWriter?.Dispose();
        _logWriter = null;
        _logAppendStream?.Dispose();
        _logAppendStream = null;
    }

    // -----------------------------------------------------------------------
    // Lookup (read path — lock-free)

    private bool TryFindInIndex(Hash32 hash, out IndexEntry entry)
    {
        // 1. Hot dictionary (log entries)
        if (_logDict.TryGetValue(hash, out entry))
            return true;

        // 2. Segments newest-first: bloom → binary search
        var segs = _segments; // volatile snapshot
        foreach (var seg in segs.Entries)
        {
            if (seg.Bloom is not null && !seg.Bloom.MightContain(hash))
                continue;

            var found = seg.Segment.TryFind(hash);
            if (found.HasValue)
            {
                entry = found.Value;
                return true;
            }
        }

        return false;
    }

    // -----------------------------------------------------------------------
    // Log flush → new segment (called under _writeLock)

    private async Task FlushLogToSegmentAsync(CancellationToken ct = default)
    {
        if (_logEntryCount == 0)
            return;

        var sorted = _logDict
            .OrderBy(static kvp => kvp.Key)
            .Select(static kvp => (kvp.Key, kvp.Value))
            .ToList();

        var segPath   = NextSegmentPath(0);
        var bloomPath = Path.ChangeExtension(segPath, ".bloom");

        var bloom = new PackIndexBloomFilter(sorted.Count);
        foreach (var (hash, _) in sorted)
            bloom.Add(hash);

        // Both durable (directory entry included) before the log is emptied below: otherwise a
        // power loss could keep the truncation and drop the segment that replaced the log.
        await DurableFile.WriteAsync(bloomPath, bloom.Serialize(), ct).ConfigureAwait(false);
        await SortedIndexSegment.WriteAsync(segPath, sorted, ct).ConfigureAwait(false);

        var newSegment = new SortedIndexSegment(segPath);
        _segments = _segments.Prepend(new SegmentEntry(segPath, newSegment, bloom));

        // Truncate log and reset in-memory state
        CloseLogAppendStream();
        DurableFile.Truncate(_logFilePath, createIfMissing: true);
        _logDict       = new ConcurrentDictionary<Hash32, IndexEntry>();
        _logEntryCount = 0;
        _pending.RewriteLog = false; // the log now matches memory: both are empty
    }

    private string NextSegmentPath(int level)
    {
        var namePrefix = Path.GetFileName(_indexFilePrefix);
        var segPattern = $"{namePrefix}.seg-{level}??.idx";
        var highest = Directory.EnumerateFiles(_directory, segPattern)
            .Where(static f => f.EndsWith(".idx", StringComparison.OrdinalIgnoreCase)) // never a temp or sidecar
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Select(name =>
            {
                // name = "chunks000.seg-0NN" — last 2 chars are sequence number
                var seq = name.Length >= 2 ? name[^2..] : "";
                return int.TryParse(seq, out var n) ? n : -1;
            })
            .DefaultIfEmpty(-1)
            .Max();

        return Path.Combine(_directory, $"{namePrefix}.seg-{level}{highest + 1:D2}.idx");
    }

    // -----------------------------------------------------------------------
    // Compaction (size-tiered, called under _writeLock)

    private async Task RunCompactionIfNeededAsync(CancellationToken ct = default)
    {
        // Check levels 0 and 1 (level 2 is the maximum)
        for (var level = 0; level <= 1; level++)
            await CompactLevelAsync(level, ct).ConfigureAwait(false);
    }

    private async Task CompactLevelAsync(int level, CancellationToken ct)
    {
        // Deliberately NOT refused on a degraded bucket: a merge only deletes segments it loaded
        // and fully copied into its output, and never touches a segment that failed to load
        // (that one is not in _segments, and NextSegmentPath steps over its file name). Refusing
        // would instead let level-0 segments pile up past the two-digit sequence in their names.
        var allSegs = _segments.Entries;

        // Collect segments at this level (oldest = tail, since list is newest-first)
        var atLevel = allSegs
            .Where(e => SortedIndexSegment.GetLevel(Path.GetFileName(e.SegmentPath)) == level)
            .ToArray();

        if (atLevel.Length < CompactionFanIn)
            return;

        // Oldest CompactionFanIn segments (tail of newest-first list)
        var toMerge = atLevel[^CompactionFanIn..];

        // K-way merge
        var merged = MergeSegments(toMerge.Select(static e => e.Segment).ToArray());

        var targetLevel  = level + 1;
        var outSegPath   = NextSegmentPath(targetLevel);
        var outBloomPath = Path.ChangeExtension(outSegPath, ".bloom");

        var bloom = new PackIndexBloomFilter(Math.Max(merged.Count, 1));
        foreach (var (hash, _) in merged)
            bloom.Add(hash);

        // Durable before the merged inputs are deleted below.
        await DurableFile.WriteAsync(outBloomPath, bloom.Serialize(), ct).ConfigureAwait(false);
        await SortedIndexSegment.WriteAsync(outSegPath, merged, ct).ConfigureAwait(false);

        var newSeg = new SortedIndexSegment(outSegPath);

        // Rebuild segment list: remove merged, add the output where it belongs. Not simply in
        // front: the remaining level-N segments are newer than everything just merged, and a
        // hash indexed again by a repair must keep resolving to its newest entry.
        var remaining = allSegs
            .Where(e => !toMerge.Contains(e))
            .Append(new SegmentEntry(outSegPath, newSeg, bloom));

        _segments = new SegmentList(OrderNewestFirst(remaining, static e => e.SegmentPath).ToArray());

        // Close + delete old segment files
        foreach (var seg in toMerge)
        {
            RetireSegment(seg.Segment);
            TryDeleteFile(seg.SegmentPath);
            TryDeleteFile(Path.ChangeExtension(seg.SegmentPath, ".bloom"));
        }
    }

    private static List<(Hash32 Hash, IndexEntry Entry)> MergeSegments(SortedIndexSegment[] segments)
    {
        // Read all entries from all segments, sort, de-duplicate. The sort is stable and the
        // segments arrive newest-first, so the entry kept for a hash indexed twice (a repaired
        // one) is the newest — the same one a lookup resolves.
        var all = segments
            .SelectMany(static seg => seg.ReadAllEntries())
            .OrderBy(static e => e.Hash)
            .ToList();

        var result = new List<(Hash32, IndexEntry)>(all.Count);
        Hash32? last = null;
        foreach (var (hash, entry) in all)
        {
            if (last.HasValue && last.Value == hash)
                continue;
            result.Add((hash, entry));
            last = hash;
        }
        return result;
    }

    // -----------------------------------------------------------------------
    // Public write API

    /// <summary>
    /// Stores <paramref name="data"/> under <paramref name="hash"/>, deduplicating against the
    /// existing index.
    /// </summary>
    /// <returns>
    /// <c>WasNew</c> — whether bytes were actually appended, and <c>Length</c> — the physical
    /// size of the pack entry either way.
    ///
    /// <para>
    /// The length is reported even for a duplicate on purpose. Callers maintain a database
    /// catalogue alongside the pack store, and the two can legitimately disagree: a crash
    /// between the pack append and the catalogue insert, or a garbage-collection quarantine
    /// that dropped the catalogue row while deliberately leaving the bytes in place. If a
    /// duplicate reported nothing, the caller would have no size to write and the catalogue
    /// would stay permanently out of step with the store.
    /// </para>
    /// <para>
    /// A duplicate is only accepted once the existing entry has been read back and found intact
    /// (see <see cref="ExistingEntryProblemAsync"/>). When it is not — the pack is gone or
    /// truncated, the entry is corrupt, or the index points at another object's bytes — the
    /// upload is stored as a fresh entry and the index is repointed to it, and <c>WasNew</c> is
    /// <see langword="true"/>. Without this, re-uploading the content of a damaged object was
    /// deduplicated against the dead entry and repaired nothing (audit F14, experiment E11). An
    /// intact entry is never replaced.
    /// </para>
    /// <para>
    /// The read-back costs one entry read, decompression and hash per duplicate. Callers in the
    /// server only write what the catalogue reports missing, so a duplicate here is the rare case
    /// (a catalogue row lost in a crash or dropped by GC quarantine, two sessions racing on the
    /// same object, or a repair) — not every deduplicated chunk of every release.
    /// </para>
    /// </returns>
    /// <exception cref="IOException">
    /// The existing entry could not be read to decide whether it is intact. That is not evidence
    /// of damage, so nothing is repointed and the write fails instead of quietly keeping an entry
    /// nobody has looked at.
    /// </exception>
    public async Task<(bool WasNew, int Length)> WriteIndexedDataAsync(Hash32 hash, ReadOnlyMemory<byte> data)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        // Fast path: lock-free duplicate check, trusted only once the stored copy checks out.
        if (TryFindInIndex(hash, out var existing) && !IsDoomed(hash, existing) && await ExistingEntryProblemAsync(hash, existing).ConfigureAwait(false) is null)
            return (false, existing.Length);

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Double-check under the write lock: another writer may have stored or repaired it.
            // An entry a reclaim has condemned is not a duplicate to adopt: its bytes are about to
            // be dropped, so a fresh copy is stored and the index repointed, and the reclaim keeps
            // the new entry (it only removes an index entry still pointing at the doomed bytes).
            string? problem = null;
            var supersedes = TryFindInIndex(hash, out existing);
            if (supersedes)
            {
                problem = IsDoomed(hash, existing)
                    ? BeingReclaimedProblem
                    : await ExistingEntryProblemAsync(hash, existing).ConfigureAwait(false);
                if (problem is null)
                    return (false, existing.Length);
            }

            var length = await AppendAndIndexUnderLockAsync(hash, data, supersedes ? existing : null, problem).ConfigureAwait(false);
            return (true, length);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Stores <paramref name="data"/> as a fresh entry for <paramref name="hash"/> even though the
    /// index may resolve the hash to an entry that is intact as bytes, and repoints the index to
    /// the new one.
    /// </summary>
    /// <remarks>
    /// For the one case the store cannot judge on its own: an object whose bytes are a valid entry
    /// with the right key but whose <em>meaning</em> is wrong — a file definition whose chunk list
    /// does not reassemble to the file it names. Only a caller that has proven both that the stored
    /// object is wrong and that <paramref name="data"/> is right may call this; everything else goes
    /// through <see cref="WriteIndexedDataAsync"/>, which never replaces an intact entry. Identical
    /// bytes are not stored twice.
    /// </remarks>
    /// <returns><see langword="false"/> when the stored entry already holds exactly <paramref name="data"/>.</returns>
    public async Task<bool> ReplaceIndexedDataAsync(Hash32 hash, ReadOnlyMemory<byte> data, string reason)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IndexEntry? superseded = null;
            if (TryFindInIndex(hash, out var existing))
            {
                superseded = existing;
                if (!IsDoomed(hash, existing) &&
                    await ExistingEntryProblemAsync(hash, existing).ConfigureAwait(false) is null &&
                    (await ReadEntryAsync(existing).ConfigureAwait(false)).AsSpan().SequenceEqual(data.Span))
                {
                    return false;
                }
            }

            await AppendAndIndexUnderLockAsync(hash, data, superseded, reason).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<byte[]?> ReadEntryAsync(IndexEntry entry)
    {
        await using var fs = new FileStream(PackFilePath(entry.FileNo), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        return await PackFileEntry.ReadAtAsync(fs.SafeFileHandle, entry.Offset).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends <paramref name="data"/> to the append pack and indexes it under
    /// <paramref name="hash"/>, superseding <paramref name="superseded"/> when given. Must run
    /// under <see cref="_writeLock"/>.
    /// </summary>
    /// <returns>The physical length of the new entry.</returns>
    private async Task<int> AppendAndIndexUnderLockAsync(Hash32 hash, ReadOnlyMemory<byte> data, IndexEntry? superseded, string? problem)
    {
        // Crash damage found at load must be cleaned up before anything is appended after it.
        await ApplyPendingRepairsUnderLockAsync().ConfigureAwait(false);

        var dataStream = await GetWritableDataFileAsync().ConfigureAwait(false);
        var fileNo     = _currentFileNumber;

        var (offset, length) = await PackFileEntry.WriteAsync(dataStream, data).ConfigureAwait(false);
        dataStream.Flush(flushToDisk: true);
        _currentStreamLength += length;

        var entry = new IndexEntry(fileNo, offset, length);

        // Newest wins everywhere a hash can be indexed twice: the log (memory and replay), the
        // log over the segments, and newer segments over older ones (OrderNewestFirst).
        var supersededInLog = _logDict.ContainsKey(hash);
        _logDict[hash] = entry;

        if (supersededInLog)
        {
            // The log on disk still holds the old record. If that record points at a pack that
            // is gone or shorter than it says, replaying the log on the next open stops there
            // and would drop this record and everything after it; rewrite the log without it.
            CloseLogAppendStream();
            await RewriteLogFromMemoryAsync().ConfigureAwait(false);
            _logEntryCount = _logDict.Count;
        }
        else
        {
            AppendLogEntry(hash, fileNo, offset, length);
            _logEntryCount++;
        }

        if (superseded is { } reclaimed && ReferenceEquals(problem, BeingReclaimedProblem))
        {
            Logger.LogInformation(
                "Bucket {Bucket}: {Hash} was written while garbage collection is reclaiming its old entry {Old}; stored a fresh copy at {New}",
                _bucketName, hash.ToHexString(), $"{Path.GetFileName(PackFilePath(reclaimed.FileNo))}@{reclaimed.Offset}",
                $"{Path.GetFileName(PackFilePath(fileNo))}@{offset}+{length}");
        }
        else if (superseded is { } old)
        {
            var description = $"re-indexed {hash.ToHexString()} to a fresh copy at {Path.GetFileName(PackFilePath(fileNo))}@{offset}+{length}; " +
                              $"the previous entry {Path.GetFileName(PackFilePath(old.FileNo))}@{old.Offset}+{old.Length} was unusable ({problem})";
            Logger.LogWarning("Bucket {Bucket}: repaired by upload — {Repair}", _bucketName, description);
            _monitor.ReportRepair(_bucketName, description);
            _droppedAtLoad.TryRemove(hash, out _);
        }

        if (_logEntryCount >= LogFlushThreshold)
        {
            await FlushLogToSegmentAsync().ConfigureAwait(false);
            await RunCompactionIfNeededAsync().ConfigureAwait(false);
        }

        return length;
    }

    /// <summary>
    /// Why the indexed entry for <paramref name="hash"/> cannot serve it, or <see langword="null"/>
    /// when it is intact: its pack exists, the entry lies inside it, is a valid checksummed entry
    /// of the indexed length, and its content re-derives to <paramref name="hash"/>.
    /// </summary>
    /// <exception cref="IOException">The pack exists but could not be read (not evidence of damage).</exception>
    private async Task<string?> ExistingEntryProblemAsync(Hash32 hash, IndexEntry entry)
    {
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(PackFilePath(entry.FileNo), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "its pack file does not exist";
        }

        using (handle)
        {
            var packLength = RandomAccess.GetLength(handle);
            if (entry.Offset < 0 || entry.Offset + entry.Length > packLength)
                return $"it lies beyond the end of its pack ({packLength} bytes)";

            var probe = await PackFileEntry.ProbeAtAsync(handle, entry.Offset, packLength, decompress: true).ConfigureAwait(false);
            if (!probe.IsValid)
                return probe.Problem;

            if (probe.Length != entry.Length)
                return $"the entry there is {probe.Length} bytes, the index says {entry.Length}";

            Hash32 key;
            try
            {
                key = _computeHash(probe.Data);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or EndOfStreamException or ArgumentException)
            {
                return $"its payload cannot be read as this kind of object ({ex.Message})";
            }

            return key == hash ? null : $"its content is another object's ({key.ToHexString()})";
        }
    }

    // -----------------------------------------------------------------------
    // Public read API

    public async Task<byte[]> ReadIndexedDataAsync(Hash32 hash)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        if (!TryFindInIndex(hash, out var entry) &&
            (!await RecheckSegmentFilesAsync().ConfigureAwait(false) || !TryFindInIndex(hash, out entry)))
        {
            ThrowIfIndexIncomplete(hash);
            throw new KeyNotFoundException($"No data with index {hash.ToHexString()}.");
        }

        var path = $"{_dataFilePrefix}-{entry.FileNo}.pack";

        await using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 1,
            options: FileOptions.Asynchronous | FileOptions.RandomAccess);

        return await PackFileEntry.ReadAtAsync(fs.SafeFileHandle, entry.Offset).ConfigureAwait(false)
               ?? throw new InvalidDataException($"Failed to read data for index {hash.ToHexString()}.");
    }

    // -----------------------------------------------------------------------
    // Rebuild / maintenance

    /// <summary>
    /// The exception that caused the most recent <see cref="RebuildIndexFile"/>
    /// to return <c>false</c>, or <c>null</c> if it succeeded. A rebuild failure
    /// is otherwise indistinguishable from any other, which makes a store that
    /// needs migrating very hard to diagnose from the outside.
    /// </summary>
    public Exception? LastRebuildError { get; private set; }

    /// <summary>
    /// Damaged pack ranges the most recent <see cref="RebuildIndexFile"/> skipped, one line each
    /// (<c>pack@offset+length: reason</c>). Their bytes are not valid entries and were not
    /// indexed; every valid entry around them was.
    /// </summary>
    public IReadOnlyList<string> LastRebuildSkipped { get; private set; } = [];

    /// <summary>
    /// Scans all pack files for this prefix, rebuilds the index from scratch,
    /// and writes a single sorted segment (choosing the level based on entry count).
    ///
    /// <para>
    /// Damaged entries are skipped and reported in <see cref="LastRebuildSkipped"/> instead of
    /// failing the bucket: one rotted or torn entry used to make every intact object in the
    /// bucket un-re-indexable (audit F04/F14, E3/E11/E13). The rebuild still fails — leaving
    /// the current index untouched — when a pack cannot be <em>read</em> (an I/O error is not
    /// evidence of damage, and indexing around it would drop a whole pack), or when valid
    /// entries cannot be keyed (a pre-LSM file-definition bucket; see StoreMigration).
    /// </para>
    /// </summary>
    public async Task<bool> RebuildIndexFile()
    {
        await EnsureIndexLoadedAsync().ConfigureAwait(false);
        await _writeLock.WaitAsync().ConfigureAwait(false);

        try
        {
            return await RebuildIndexUnderLockAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// The body of <see cref="RebuildIndexFile"/>. Must run under <see cref="_writeLock"/>, which
    /// is not re-entrant: a caller that already holds it (the pack rewrite) calls this directly
    /// instead of <see cref="RebuildIndexFile"/>, which would wait on its own lock forever
    /// (audit F17, experiment E9).
    /// </summary>
    private async Task<bool> RebuildIndexUnderLockAsync()
    {
        LastRebuildError = null;
        LastRebuildSkipped = [];

        try
        {
            // Retired packs hold only entries that compaction already copied forward;
            // re-indexing them would resurrect the garbage the copy-forward dropped.
            var fileNumbers = EnumeratePackFileNumbers(includeRetired: false)
                .Order()
                .ToArray();

            // A bucket with no data at all has nothing to rebuild; publishing would only
            // create index files for it.
            if (fileNumbers.Length == 0 && _segments.Entries.Count == 0 && _logDict.IsEmpty && _unloadedSegments.IsEmpty && !File.Exists(_logFilePath))
            {
                ClearDegradedAfterRebuild();
                return true;
            }

            var rebuilt = new Dictionary<Hash32, IndexEntry>();
            var skipped = new List<string>();

            foreach (var fileNo in fileNumbers)
            {
                var dataFile = PackFilePath(fileNo);

                using var handle = File.OpenHandle(dataFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                var length = RandomAccess.GetLength(handle);

                await foreach (var item in PackFileEntry.ScanAsync(handle, 0, length, decompress: true).ConfigureAwait(false))
                {
                    if (!item.IsValid)
                    {
                        skipped.Add($"{Path.GetFileName(dataFile)}@{item.Offset}+{item.Length}: {item.Problem}");
                        continue;
                    }

                    var hash = _computeHash(item.Data);
                    rebuilt.TryAdd(hash, new IndexEntry(fileNo, item.Offset, (int)item.Length));
                }
            }

            foreach (var line in skipped)
                Logger.LogError("Bucket {Bucket}: rebuild skipped damaged pack range {Range}; every valid entry around it was indexed", _bucketName, line);

            // Swap the freshly derived index in without ever leaving the bucket unindexed —
            // a rebuild runs against a live store, and a reader that lands in the gap would be
            // told a perfectly healthy object does not exist.
            await PublishIndexUnderLockAsync(rebuilt, CancellationToken.None).ConfigureAwait(false);

            LastRebuildSkipped = skipped;

            // The index now covers every valid entry in every pack, so it is whole again.
            ClearDegradedAfterRebuild();
            return true;
        }
        catch (Exception ex)
        {
            LastRebuildError = ex;
            return false;
        }
    }

    /// <summary>
    /// Rewrites all pack files (keeping every valid entry), then rebuilds the index.
    /// </summary>
    public Task<bool> RebuildPackFilesAsync()
        => RebuildPackFilesAsync(shouldKeep: null);

    /// <summary>
    /// Rewrites the bucket's pack files without the entries <paramref name="shouldKeep"/> rejects,
    /// then rebuilds the index. Pass <c>null</c> to keep every entry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only reached through <c>RepackFileDefsAsync</c> on legacy stores with misrouted file
    /// definitions. It used to deadlock on its own write lock (audit F17, experiment E9), replace
    /// packs with a delete followed by a move (a crash in between lost the pack), and copy entries
    /// with checks disabled, which re-checksummed corrupt entries into valid-looking ones.
    /// </para>
    /// <para>
    /// Now a pack is only rewritten when it is entirely valid and at least one entry is dropped;
    /// a pack holding any damaged range is left byte-for-byte untouched and reported (the index
    /// rebuild that follows indexes every valid entry around the damage). A rewrite goes to a
    /// temp file that is flushed to disk and then atomically replaces the pack (see
    /// <see cref="DurableFile.Replace"/>). Because a rewritten pack invalidates the offsets the
    /// current index holds, the bucket is marked degraded — durably, before the first pack is
    /// replaced — and only the index rebuild at the end clears it, so a crash in between can
    /// never leave a bucket that looks healthy but points at the wrong bytes.
    /// </para>
    /// </remarks>
    public async Task<bool> RebuildPackFilesAsync(Func<byte[], bool>? shouldKeep)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        if (IsDegraded)
        {
            Logger.LogError("Bucket {Bucket}: pack rewrite REFUSED because the bucket is degraded ({Reason})", _bucketName, RefusalReason());
            return false;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsDegraded)
            {
                Logger.LogError("Bucket {Bucket}: pack rewrite REFUSED because the bucket is degraded ({Reason})", _bucketName, RefusalReason());
                return false;
            }

            // A torn append-pack tail found at load is cut before anything is rewritten, exactly as
            // it would be before the next append.
            await ApplyPendingRepairsUnderLockAsync().ConfigureAwait(false);

            // The append stream holds the newest pack open without FILE_SHARE_DELETE; on Windows
            // replacing that pack would fail with a sharing violation. The write lock is held, so
            // nothing can append until the next write reopens it.
            _currentStream?.Dispose();
            _currentStream       = null;
            _currentFileNumber   = int.MinValue;
            _currentStreamLength = 0;

            Exception? rewriteError = null;
            try
            {
                var fileNumbers = EnumeratePackFileNumbers(includeRetired: false).Order().ToArray();
                var markedDegraded = false;

                foreach (var fileNo in fileNumbers)
                {
                    var dataFile = PackFilePath(fileNo);
                    var tempFile = await WriteFilteredPackAsync(dataFile, shouldKeep).ConfigureAwait(false);
                    if (tempFile is null)
                        continue;

                    if (!markedDegraded)
                    {
                        // From the first replace until the index rebuild below, the index points at
                        // offsets that no longer hold the entries it names.
                        const string reason = "pack rewrite in progress: the index does not match the rewritten packs until the index rebuild completes";
                        MarkDegraded(reason, persist: false);
                        await WriteDegradedMarkerAsync(reason).ConfigureAwait(false);
                        markedDegraded = true;
                    }

                    try
                    {
                        await RetryIoAsync(() =>
                        {
                            DurableFile.Replace(tempFile, dataFile);
                            return Task.CompletedTask;
                        }).ConfigureAwait(false);
                    }
                    catch
                    {
                        TryDeleteFile(tempFile);
                        throw;
                    }

                    Logger.LogWarning("Bucket {Bucket}: rewrote pack {Pack} without the entries that no longer belong to it", _bucketName, Path.GetFileName(dataFile));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Rebuild the index anyway: whatever was already replaced must be indexed at its new
                // offsets, and a failed rebuild leaves the bucket degraded, which is the truth.
                rewriteError = ex;
                Logger.LogError(ex, "Bucket {Bucket}: pack rewrite failed; rebuilding the index over the packs as they are", _bucketName);
            }

            var rebuilt = await RebuildIndexUnderLockAsync().ConfigureAwait(false);
            return rebuilt && rewriteError is null;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Copies the valid entries of <paramref name="dataFile"/> that <paramref name="shouldKeep"/>
    /// accepts into a new, fsynced temp file next to it.
    /// </summary>
    /// <returns>
    /// The temp file, or <see langword="null"/> when the pack must stay as it is: nothing would be
    /// dropped, or the pack holds a damaged range (copying around it would launder or lose it).
    /// </returns>
    private async Task<string?> WriteFilteredPackAsync(string dataFile, Func<byte[], bool>? shouldKeep)
    {
        var tempFile = $"{dataFile}.{Guid.NewGuid():N}{DurableFile.TempSuffix}";
        var dropped = 0;
        var keep = true;

        try
        {
            using (var handle = File.OpenHandle(dataFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan))
            await using (var target = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 128 * 1024, FileOptions.Asynchronous))
            {
                var length = RandomAccess.GetLength(handle);

                await foreach (var item in PackFileEntry.ScanAsync(handle, 0, length, decompress: true).ConfigureAwait(false))
                {
                    if (!item.IsValid)
                    {
                        Logger.LogError(
                            "Bucket {Bucket}: pack {Pack} left unrewritten because it holds a damaged range at {Offset}+{Length} ({Problem})",
                            _bucketName, Path.GetFileName(dataFile), item.Offset, item.Length, item.Problem);
                        keep = false;
                        break;
                    }

                    if (shouldKeep is not null && !shouldKeep(item.Data!))
                    {
                        dropped++;
                        continue;
                    }

                    await PackFileEntry.WriteAsync(target, item.Data).ConfigureAwait(false);
                }

                if (keep && dropped > 0)
                {
                    await target.FlushAsync().ConfigureAwait(false);
                    target.Flush(flushToDisk: true);
                }
            }
        }
        catch
        {
            TryDeleteFile(tempFile);
            throw;
        }

        if (keep && dropped > 0)
            return tempFile;

        TryDeleteFile(tempFile);
        return null;
    }

    // -----------------------------------------------------------------------
    // Garbage collection primitives
    //
    // The invariant these rely on: a pack file is append-only and is never modified in
    // place. Position within a bucket is therefore a total order on write time, and the
    // bytes behind an address a reader already resolved cannot move or change under it.
    // Reclaim honours that by copying live entries into a *new* pack and retiring the old
    // one afterwards, never by rewriting it.

    /// <summary>
    /// Captures the bucket's current append position.
    ///
    /// <para>
    /// Everything beyond the returned per-pack lengths, and everything in a pack created later,
    /// is written after this call, so it cannot have been part of the object graph a mark phase
    /// starting now will observe.
    /// Treating those entries as implicitly live is what lets the collector run against
    /// live ingest traffic without coordinating with writers.
    /// </para>
    /// </summary>
    public async Task<GcBucketWatermark> SnapshotWatermarkAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var numbers = EnumeratePackFileNumbers(includeRetired: false).ToArray();
            if (numbers.Length == 0)
                return GcBucketWatermark.Empty;

            // Every pack and its length, not just the highest-numbered one: numbers are allocated
            // lowest-free, so the pack appended to next can carry any number (audit F08).
            var lengths = new Dictionary<int, long>(numbers.Length);
            var appendTarget = _currentFileNumber != int.MinValue ? _currentFileNumber : AdoptableAppendPack(numbers);

            foreach (var number in numbers)
            {
                // The append stream's own length is authoritative while it is open; the file
                // length can lag behind buffered writes.
                var length = _currentFileNumber == number && _currentStream is not null
                    ? _currentStreamLength
                    : new FileInfo(PackFilePath(number)).Length;

                // A torn tail found at load is cut before the next append, and that append then
                // lands below the length measured here. Measure up to the cut instead, so the
                // append still counts as after the snapshot. When the append pack could not even
                // be read at load, where the cut will fall is unknown: none of it is a candidate
                // this run, which only defers collection.
                if (_pending.PackFileNo == number)
                    length = Math.Min(length, _pending.PackTruncateTo);
                else if (_pending.TailValidationOutstanding && number == appendTarget)
                    length = 0;

                lengths[number] = length;
            }

            return new GcBucketWatermark(lengths);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Resolves <paramref name="hashes"/> against the live index and condemns the entries found
    /// (<see cref="DoomedEntries"/>), atomically with respect to writes of this bucket.
    /// </summary>
    /// <returns>
    /// The condemned entries, and the hashes the index does not resolve — or <see langword="null"/>
    /// for the latter when the index is known to be incomplete, where a miss proves nothing.
    /// </returns>
    internal async Task<(List<GcObjectRef> Doomed, List<Hash32>? NotIndexed)> CondemnForReclaimAsync(
        IReadOnlyCollection<Hash32> hashes, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (DoomedEntries is null)
            throw new InvalidOperationException("This handler is not attached to a store and cannot take part in a reclaim.");

        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        var doomed = new List<GcObjectRef>(hashes.Count);
        var notIndexed = new List<Hash32>();

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var hash in hashes)
            {
                if (TryFindInIndex(hash, out var entry))
                {
                    DoomedEntries.Add(hash, entry.FileNo, entry.Offset);
                    doomed.Add(new GcObjectRef(hash, entry.FileNo, entry.Offset, entry.Length));
                }
                else
                {
                    notIndexed.Add(hash);
                }
            }

            var complete = !IsDegraded && _unloadedSegments.IsEmpty;
            return (doomed, complete ? notIndexed : null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Materialises the bucket's entire index as a hash → location map, resolving shadowed
    /// entries exactly the way <see cref="TryFindInIndex"/> does so that the snapshot and the
    /// live read path can never disagree.
    /// </summary>
    public async Task<Dictionary<Hash32, IndexEntry>> SnapshotIndexAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        var log  = _logDict;      // volatile field read once
        var segs = _segments;     // volatile field read once

        var result = new Dictionary<Hash32, IndexEntry>(log.Count + 1024);

        foreach (var kvp in log)
            result[kvp.Key] = kvp.Value;

        foreach (var seg in segs.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // TryAdd, not indexer assignment: lookup order is log first, then segments
            // newest-first, and the first hit wins. Mirroring that here keeps the snapshot
            // faithful even when the same hash appears in more than one tier.
            foreach (var (hash, entry) in seg.Segment.ReadAllEntries())
                result.TryAdd(hash, entry);
        }

        return result;
    }

    /// <summary>
    /// Physically removes <paramref name="doomed"/> from the bucket and republishes the index
    /// without them.
    ///
    /// <para>
    /// Work is done per source pack file. A pack is only touched when it is sealed (not the
    /// one currently being appended to), not already retired, and dead enough to be worth the
    /// rewrite. Its surviving entries are streamed into a freshly allocated pack, the bucket
    /// index is rebuilt to point at the new locations, and only then is the source marked
    /// retired — it stays on disk and readable until
    /// <see cref="PurgeObsoletePacksAsync"/> confirms nothing references it any more.
    /// </para>
    /// <para>
    /// Objects in packs that were skipped are counted in
    /// <see cref="GcReclaimResult.DeferredObjects"/>; the caller must keep their tombstones.
    /// </para>
    /// </summary>
    public async Task<GcReclaimResult> ReclaimAsync(
        IReadOnlyCollection<GcObjectRef> doomed,
        GarbageCollectionOptions options,
        GcCompactionBudget budget,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(options);

        var result = new GcReclaimResult();
        if (doomed.Count == 0)
            return result;

        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        if (IsDegraded)
        {
            // Compaction republishes the bucket index from what is loaded and retires the
            // sources; with part of the index missing, that would drop live objects with them.
            Logger.LogError("Bucket {Bucket}: compaction REFUSED because the bucket is degraded ({Reason}); run an index rebuild", _bucketName, RefusalReason());
            result.DeferredObjects = doomed.Count;
            result.Warnings.Add($"bucket is degraded, reclaim refused until an index rebuild succeeds: {RefusalReason()}");
            return result;
        }

        var doomedByPack = doomed
            .GroupBy(static d => d.FileNo)
            .ToDictionary(static g => g.Key, static g => g.ToList());

        // The pack being appended to right now is off-limits: rewriting it would race the
        // writer, and its entries would be re-added behind our back. Deferring costs a run.
        int appendFileNo;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            appendFileNo = _currentFileNumber;
            if (appendFileNo == int.MinValue)
                appendFileNo = AdoptableAppendPack(EnumeratePackFileNumbers(includeRetired: false));
        }
        finally
        {
            _writeLock.Release();
        }

        // Sources are merged into ONE output rather than rewritten one-for-one. Compacting each
        // pack into its own successor keeps the file count constant per compaction but never
        // reduces it, so every seal/compact cycle strands another survivor pack and a bucket
        // accumulates them without bound. Folding the small ones together is what makes the
        // count come back down.
        // Two independent reasons to rewrite a pack, kept apart on purpose: enough of it is dead
        // (the ratio gate), or it is small enough that carrying it as its own file costs more
        // than folding it in. Conflating them would let a single pack with sub-threshold garbage
        // be rewritten on its own, which is exactly what the ratio gate exists to prevent.
        var garbageSources = new List<int>();
        var sizeSources = new List<int>();
        var deferredForCap = 0;

        foreach (var (fileNo, deadEntries) in doomedByPack.OrderByDescending(static kv => kv.Value.Sum(static d => (long)d.Length)))
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(RetiredMarkerPath(fileNo)) || !File.Exists(PackFilePath(fileNo)))
            {
                result.DeferredObjects += deadEntries.Count;
                continue;
            }

            if (fileNo == appendFileNo)
            {
                // Rewriting the append target would race the writer, so this pass cannot reclaim
                // it. Sealing it is the escape: the pack stops being the append target, and the
                // ordinary path collects it on a later run. Without this, a bucket that never
                // reached the 4 GiB rollover would defer the same objects forever.
                if (options.SealAppendPackForCompaction &&
                    IsWorthCompacting(fileNo, deadEntries, options) &&
                    await TrySealAppendPackAsync(fileNo, ct).ConfigureAwait(false))
                {
                    result.PacksSealed++;
                }

                result.DeferredObjects += deadEntries.Count;
                continue;
            }

            if (garbageSources.Count >= options.MaxPacksToCompactPerRun || !IsWorthCompacting(fileNo, deadEntries, options))
            {
                // Over the per-bucket cap, or not enough of it is dead to pay for the rewrite on
                // garbage grounds alone. It may still be folded in below on size.
                deferredForCap += deadEntries.Count;
                continue;
            }

            // The run-wide allowance is what bounds peak disk: the source and its rewritten copy
            // coexist until the drain window passes, so anything claimed here is space the volume
            // has to hold twice. Refused packs keep their tombstones for the next run.
            if (!budget.TryReserve(SafePackLength(fileNo)))
            {
                deferredForCap += deadEntries.Count;
                continue;
            }

            garbageSources.Add(fileNo);
        }

        // Fold in packs that are merely small. They may hold no garbage at all — they are here
        // because a bucket left holding many part-full packs wastes a file handle and a seek
        // each, and nothing else in the design ever consolidates them.
        foreach (var fileNo in SmallMergeCandidates(garbageSources, appendFileNo, options))
        {
            if (garbageSources.Count + sizeSources.Count >= options.MaxPacksToCompactPerRun)
                break;

            // Consolidation is a convenience, not a reclaim, so it never overspends: a refused
            // reservation ends the fold-in rather than deferring anything.
            if (!budget.TryReserve(SafePackLength(fileNo)))
                break;

            sizeSources.Add(fileNo);
        }

        var sources = garbageSources.Concat(sizeSources).ToList();

        // Rewriting one pack into one pack only pays when the ratio gate cleared it. Merging
        // pays from two sources up, because that is when the file count actually comes down.
        var worthDoing = garbageSources.Count > 0 || sources.Count > 1;

        if (sources.Count == 0 || !worthDoing)
        {
            result.DeferredObjects += deferredForCap;
            return result;
        }

        var merged = await CompactPacksAsync(sources, doomedByPack, result.Warnings, ct).ConfigureAwait(false);

        if (merged is null)
        {
            result.DeferredObjects += deferredForCap + sources.Sum(fileNo => doomedByPack.TryGetValue(fileNo, out var d) ? d.Count : 0);
            return result;
        }

        result.PacksCompacted += merged.PacksRewritten;
        result.PacksRetired   += merged.PacksDroppedWhole;
        result.ReclaimedBytes += merged.FreedBytes;
        result.ReclaimedHashes.AddRange(merged.RemovedHashes);
        result.DeferredObjects += deferredForCap
            + sources.Sum(fileNo => doomedByPack.TryGetValue(fileNo, out var d) ? d.Count : 0)
            - merged.RemovedHashes.Count;

        return result;
    }

    /// <summary>
    /// Packs worth folding into this run's merge purely because they are small, ordered smallest
    /// first and stopping once the combined source size would exceed the ceiling.
    /// </summary>
    private IEnumerable<int> SmallMergeCandidates(List<int> alreadyChosen, int appendFileNo, GarbageCollectionOptions options)
    {
        if (options.MergePacksBelowBytes <= 0)
            yield break;

        var budget = options.MaxMergedPackBytes;
        foreach (var chosen in alreadyChosen)
            budget -= SafePackLength(chosen);

        if (budget <= 0)
            yield break;

        var candidates = EnumeratePackFileNumbers(includeRetired: false)
            .Where(n => n != appendFileNo && !alreadyChosen.Contains(n))
            .Select(n => (FileNo: n, Length: SafePackLength(n)))
            .Where(c => c.Length > 0 && c.Length <= options.MergePacksBelowBytes)
            .OrderBy(static c => c.Length);

        foreach (var (fileNo, length) in candidates)
        {
            if (length > budget)
                yield break;

            budget -= length;
            yield return fileNo;
        }
    }

    /// <summary>
    /// Size of a pack file, or 0 when it has gone away underneath us.
    /// </summary>
    private long SafePackLength(int fileNo)
    {
        try
        {
            var info = new FileInfo(PackFilePath(fileNo));
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether enough of <paramref name="fileNo"/> is dead to justify rewriting it.
    /// </summary>
    private bool IsWorthCompacting(int fileNo, List<GcObjectRef> deadEntries, GarbageCollectionOptions options)
    {
        var packLength = new FileInfo(PackFilePath(fileNo)).Length;
        if (packLength <= 0)
            return false;

        var deadBytes = deadEntries.Sum(static d => (long)d.Length);
        return (double)deadBytes / packLength >= options.MinimumPackGarbageRatio;
    }

    /// <summary>
    /// Closes the bucket's current pack and starts a new one, so the closed pack becomes an
    /// ordinary compaction candidate. Returns <see langword="false"/> when the pack is no longer
    /// the append target, in which case there is nothing to seal.
    /// </summary>
    /// <remarks>
    /// The seal has to survive a restart, or the next process would simply adopt the same pack
    /// again and the deferral would resume. It does through the pack's <c>.sealed</c> marker
    /// (<see cref="SealedMarkerSuffix"/>): <see cref="OpenCurrentWritableFileAsync"/> never adopts a
    /// sealed pack. No existing entry is read, moved or rewritten, so a crash anywhere in here
    /// leaves the bucket as it was, plus at most a marker and one empty pack file.
    /// </remarks>
    private async Task<bool> TrySealAppendPackAsync(int fileNo, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check under the lock: the append target may have rolled over on its own between
            // the unlocked read at the top of the pass and now.
            var current = _currentFileNumber != int.MinValue
                ? _currentFileNumber
                : AdoptableAppendPack(EnumeratePackFileNumbers(includeRetired: false));

            if (current != fileNo)
                return false;

            // A torn tail must be cut before the pack is sealed for good.
            await ApplyPendingRepairsUnderLockAsync().ConfigureAwait(false);

            _currentStream?.Dispose();
            _currentStream = null;

            // The marker is durable before the successor exists, so a reopened bucket never adopts
            // the sealed pack again (an LRU eviction is enough to reopen it), whatever number the
            // successor gets. That is what lets the successor take the lowest free number.
            await SealPackUnderLockAsync(fileNo, ct).ConfigureAwait(false);

            _currentFileNumber = AllocatePackFileNumberUnderLock();
            await OpenSpecificWritableFileAsync(_currentFileNumber).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private sealed record PackMergeOutcome(
        List<Hash32> RemovedHashes,
        long FreedBytes,
        int PacksRewritten,
        int PacksDroppedWhole);

    /// <summary>
    /// Copies the live entries of one or more pack files forward into a single new pack,
    /// republishes the bucket index, and retires every source. Returns <see langword="null"/>
    /// when nothing could be processed and a later run should retry.
    /// </summary>
    /// <remarks>
    /// Merging several sources into one output is what keeps a bucket's file count from
    /// climbing: rewriting each source into its own successor would preserve the count forever,
    /// so the survivor packs left by successive compactions would only accumulate.
    /// </remarks>
    private async Task<PackMergeOutcome?> CompactPacksAsync(
        IReadOnlyList<int> sourceFileNos,
        Dictionary<int, List<GcObjectRef>> deadByPack,
        List<string> warnings,
        CancellationToken ct)
    {
        // Phase A — stream every source into one new pack, outside the write lock. This is the
        // expensive part and it must not block ingest. Nothing is published yet, so a crash here
        // leaves only an unreferenced temp file.
        int outputFileNo;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            outputFileNo = AllocatePackFileNumberUnderLock();
        }
        finally
        {
            _writeLock.Release();
        }

        var tempPath    = $"{_dataFilePrefix}-{outputFileNo}{CompactionTempSuffix}";
        var outputPath  = PackFilePath(outputFileNo);
        var relocations = new List<(Hash32 Hash, int SourceFileNo, IndexEntry Entry)>();
        var rewritten   = new HashSet<int>();
        var processed   = new List<int>(sourceFileNos.Count);
        long freedBytes = 0;

        // Which offsets of each source the index still resolves a live (not doomed) object to.
        // Damage under one of those means the object's only indexed copy is damaged: the pack is
        // left exactly as it is. Damage nothing live points into is garbage — typically the
        // copy a repair-by-upload superseded — and is dropped, never copied.
        var liveOffsets = await LiveOffsetsBySourceAsync(sourceFileNos, deadByPack, ct).ConfigureAwait(false);

        try
        {
            await using var target = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 256 * 1024,
                options: FileOptions.Asynchronous);

            foreach (var fileNo in sourceFileNos)
            {
                ct.ThrowIfCancellationRequested();

                var deadEntries = deadByPack.TryGetValue(fileNo, out var dead) ? dead : [];
                var deadOffsets = deadEntries.Select(static d => d.Offset).ToHashSet();
                var live = liveOffsets.GetValueOrDefault(fileNo) ?? [];

                // Everything this source contributes is written after this point, so leaving the
                // source untouched is a matter of cutting the output back to here.
                var sourceStart = target.Position;
                var sourceRelocations = new List<(Hash32 Hash, int SourceFileNo, IndexEntry Entry)>();
                long sourceFreed = 0;
                string? leaveReason = null;

                using var source = File.OpenHandle(PackFilePath(fileNo), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                var sourceLength = RandomAccess.GetLength(source);

                // The validating scan: a damaged range is reported as such and never comes back as
                // an entry. Reading with checks off — as this used to — copied a corrupt entry into
                // the output with a fresh, valid checksum, so the damage became undetectable.
                await foreach (var item in PackFileEntry.ScanAsync(source, 0, sourceLength, decompress: true, ct).ConfigureAwait(false))
                {
                    var location = $"{Path.GetFileName(PackFilePath(fileNo))}@{item.Offset}+{item.Length}";

                    if (!item.IsValid)
                    {
                        if (live.GetViewBetween(item.Offset, item.Offset + item.Length - 1).Count > 0)
                        {
                            leaveReason = $"damaged range {location} ({item.Problem}) holds an object the index still points at";
                            break;
                        }

                        sourceFreed += item.Length;
                        warnings.Add($"dropped damaged range {location} ({item.Problem}); nothing references it");
                        Logger.LogWarning("Bucket {Bucket}: compaction dropped damaged range {Range} ({Problem}); no index entry points into it", _bucketName, location, item.Problem);
                        continue;
                    }

                    if (deadOffsets.Contains(item.Offset))
                    {
                        sourceFreed += item.Length;
                        continue;
                    }

                    Hash32 hash;
                    try
                    {
                        hash = _computeHash(item.Data);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or EndOfStreamException or ArgumentException)
                    {
                        // A valid entry this category cannot key (a pre-LSM file definition). It is
                        // not garbage just because this code cannot read it; StoreMigration can.
                        leaveReason = $"valid entry {location} cannot be keyed ({ex.Message})";
                        break;
                    }

                    var (newOffset, newLength) = await PackFileEntry.WriteAsync(target, item.Data, ct).ConfigureAwait(false);
                    sourceRelocations.Add((hash, fileNo, new IndexEntry(outputFileNo, newOffset, newLength)));
                }

                if (leaveReason is not null)
                {
                    await target.FlushAsync(ct).ConfigureAwait(false);
                    target.SetLength(sourceStart);
                    target.Position = sourceStart;

                    warnings.Add($"left {Path.GetFileName(PackFilePath(fileNo))} untouched: {leaveReason}; run the verify job, and re-upload the affected content to repair it");
                    Logger.LogError(
                        "Bucket {Bucket}: compaction left {Pack} untouched: {Reason}. Its doomed objects stay until the damage is repaired",
                        _bucketName, Path.GetFileName(PackFilePath(fileNo)), leaveReason);
                    continue;
                }

                relocations.AddRange(sourceRelocations);
                if (sourceRelocations.Count > 0)
                    rewritten.Add(fileNo);
                freedBytes += sourceFreed;
                processed.Add(fileNo);
            }

            await target.FlushAsync(ct).ConfigureAwait(false);
            target.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            TryDeleteFile(tempPath);
            await ReleaseFileNumberAsync(outputFileNo).ConfigureAwait(false);
            var names = string.Join(", ", sourceFileNos.Select(n => Path.GetFileName(PackFilePath(n))));
            warnings.Add($"could not rewrite {names} ({ex.GetType().Name}: {ex.Message}); their tombstones are kept for a later run");
            return null;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            await ReleaseFileNumberAsync(outputFileNo).ConfigureAwait(false);
            throw;
        }

        if (processed.Count == 0)
        {
            // Every source was left untouched because of damage; there is nothing to publish.
            TryDeleteFile(tempPath);
            await ReleaseFileNumberAsync(outputFileNo).ConfigureAwait(false);
            return null;
        }

        // Phase B — publish. Short and under the write lock: rename the output into place,
        // rebuild the bucket index around the relocations, then retire the sources.
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-checked at the point of no return: the bucket may have become degraded while
            // Phase A streamed (a segment found missing on a read miss, for instance).
            if (IsDegraded)
            {
                TryDeleteFile(tempPath);
                _reservedFileNumbers.Remove(outputFileNo);
                warnings.Add($"bucket became degraded during compaction; nothing was published ({RefusalReason()})");
                return null;
            }

            var index = await SnapshotIndexAsync(ct).ConfigureAwait(false);
            var removed = new List<Hash32>();

            foreach (var fileNo in processed)
            {
                if (!deadByPack.TryGetValue(fileNo, out var deadEntries))
                    continue;

                foreach (var dead in deadEntries)
                {
                    // Only drop the index entry if it still points at the bytes we removed. A
                    // concurrent re-upload of the same content would have written a fresh entry
                    // elsewhere, and that one must survive.
                    if (index.TryGetValue(dead.Hash, out var current) &&
                        current.FileNo == dead.FileNo && current.Offset == dead.Offset)
                    {
                        index.Remove(dead.Hash);
                        removed.Add(dead.Hash);
                    }
                }
            }

            foreach (var (hash, sourceFileNo, entry) in relocations)
            {
                // Same rule in the other direction: never move a hash whose live location has
                // already been superseded by something newer than the pack it came from.
                if (index.TryGetValue(hash, out var current) && current.FileNo == sourceFileNo)
                    index[hash] = entry;
                else if (!index.ContainsKey(hash))
                    index[hash] = entry;
            }

            // The pack's directory entry must be durable before the index that points into it.
            // A compaction output is never an append target, so it is sealed before it appears:
            // a crash in between leaves only a marker without a pack, which the purge removes.
            if (relocations.Count > 0)
            {
                await SealPackUnderLockAsync(outputFileNo, ct).ConfigureAwait(false);
                DurableFile.Replace(tempPath, outputPath);
            }
            else
                TryDeleteFile(tempPath);

            // Either the pack now exists or it never will; the number stands on its own from here.
            _reservedFileNumbers.Remove(outputFileNo);

            await PublishIndexUnderLockAsync(index, ct).ConfigureAwait(false);

            // Retiring after the index no longer references the packs means a crash at any point
            // above leaves a consistent store — at worst some space stays occupied.
            foreach (var fileNo in processed)
            {
                await DurableFile.WriteAsync(
                    RetiredMarkerPath(fileNo),
                    System.Text.Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O")),
                    ct).ConfigureAwait(false);
            }

            return new PackMergeOutcome(
                removed,
                freedBytes,
                PacksRewritten: rewritten.Count,
                PacksDroppedWhole: processed.Count - rewritten.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// For each of <paramref name="sourceFileNos"/>, the offsets the index currently resolves a
    /// hash to, minus the entries being reclaimed.
    /// </summary>
    private async Task<Dictionary<int, SortedSet<long>>> LiveOffsetsBySourceAsync(
        IReadOnlyList<int> sourceFileNos, Dictionary<int, List<GcObjectRef>> deadByPack, CancellationToken ct)
    {
        var sources = sourceFileNos.ToHashSet();
        var result = sources.ToDictionary(static n => n, static _ => new SortedSet<long>());

        foreach (var (_, entry) in await SnapshotIndexAsync(ct).ConfigureAwait(false))
        {
            if (sources.Contains(entry.FileNo))
                result[entry.FileNo].Add(entry.Offset);
        }

        foreach (var (fileNo, dead) in deadByPack)
        {
            if (!result.TryGetValue(fileNo, out var offsets))
                continue;

            foreach (var d in dead)
                offsets.Remove(d.Offset);
        }

        return result;
    }

    /// <summary>
    /// Replaces the whole bucket index with a single sorted segment built from
    /// <paramref name="index"/>, and empties the append log.
    ///
    /// <para>
    /// Collapsing to one segment is what keeps relocation correct. Segment lookup order is
    /// positional, so an entry that moved could otherwise stay shadowed by a stale copy in an
    /// older tier. With exactly one segment and an empty log there is nowhere for a stale copy
    /// to hide. A later repair that indexes a hash again goes to the log, which lookups consult
    /// before every segment, so it shadows the published entry as it should.
    /// </para>
    /// </summary>
    private async Task PublishIndexUnderLockAsync(Dictionary<Hash32, IndexEntry> index, CancellationToken ct)
    {
        var sorted = index
            .OrderBy(static kvp => kvp.Key)
            .Select(static kvp => (kvp.Key, kvp.Value))
            .ToList();

        // Build the replacement completely before anything live is touched. Reads resolve
        // against these fields without taking a lock, so the old index has to stay whole and
        // usable right up to the instant the new one takes over — tearing it down first opens a
        // window in which a perfectly healthy object appears not to exist.
        SegmentList replacement;

        if (sorted.Count == 0)
        {
            replacement = SegmentList.Empty;
        }
        else
        {
            var level = sorted.Count > SortedIndexSegment.Level1MaxEntries ? 2
                      : sorted.Count > SortedIndexSegment.Level0MaxEntries ? 1
                      : 0;

            var segPath   = FreeSegmentPath(level);
            var bloomPath = Path.ChangeExtension(segPath, ".bloom");

            var bloom = new PackIndexBloomFilter(sorted.Count);
            foreach (var (hash, _) in sorted)
                bloom.Add(hash);

            // Durable before the log is emptied and the old segments are deleted below.
            await DurableFile.WriteAsync(bloomPath, bloom.Serialize(), ct).ConfigureAwait(false);
            await SortedIndexSegment.WriteAsync(segPath, sorted, ct).ConfigureAwait(false);

            replacement =new SegmentList([new SegmentEntry(segPath, new SortedIndexSegment(segPath), bloom)]);
        }

        var previous = _segments;

        // The handover. Segments first: until the log is cleared a reader may combine the new
        // segment with log entries that predate it, and that combination is still correct —
        // a log entry only ever points at a pack this method has not retired yet.
        _segments = replacement;

        CloseLogAppendStream();
        _logDict       = new ConcurrentDictionary<Hash32, IndexEntry>();
        _logEntryCount = 0;

        // Empty the log only if there is one. Creating an empty log in a bucket that never had
        // data made every such bucket look populated (BucketHasData), so a single rebuild turned
        // each later maintenance sweep into 8192 handler opens and LRU churn.
        DurableFile.Truncate(_logFilePath, createIfMissing: false);

        _pending.RewriteLog = false; // the log now matches memory: both are empty

        // Only now are the replaced segments unreferenced. Their files go immediately (an open
        // mapping outlives the unlink on every platform we target); the mappings themselves are
        // handed to the deferred disposer, because a reader may still be inside one.
        foreach (var entry in previous.Entries)
        {
            RetireSegment(entry.Segment);
            TryDeleteFile(entry.SegmentPath);
            TryDeleteFile(Path.ChangeExtension(entry.SegmentPath, ".bloom"));
        }

        // Any segment file left over from an earlier lifecycle is now stale too: the new segment
        // is authoritative for the whole bucket.
        var namePrefix = Path.GetFileName(_indexFilePrefix);
        var keep = replacement.Entries.Select(static e => e.SegmentPath).ToHashSet(StringComparer.Ordinal);

        foreach (var stale in Directory.EnumerateFiles(_directory, $"{namePrefix}.seg-*.idx").ToArray())
        {
            if (keep.Contains(stale) || !stale.EndsWith(".idx", StringComparison.OrdinalIgnoreCase))
                continue;

            TryDeleteFile(stale);
            TryDeleteFile(Path.ChangeExtension(stale, ".bloom"));
        }
    }

    /// <summary>
    /// The first unused segment filename at <paramref name="level"/>.
    ///
    /// <para>
    /// Publishing must not reuse the name of a segment that is still mapped: on Linux the
    /// rename would strand readers on the old inode (harmless but confusing), and on Windows it
    /// would fail outright. A bucket only ever holds a handful of segments, so the first free
    /// slot is found immediately.
    /// </para>
    /// </summary>
    private string FreeSegmentPath(int level)
    {
        var namePrefix = Path.GetFileName(_indexFilePrefix);

        for (var seq = 0; seq < 100; seq++)
        {
            var path = Path.Combine(_directory, $"{namePrefix}.seg-{level}{seq:D2}.idx");
            if (!File.Exists(path))
                return path;
        }

        throw new InvalidOperationException($"No free level-{level} segment slot for bucket '{namePrefix}'.");
    }

    /// <summary>
    /// Deletes pack files that nothing references any more and whose drain window has elapsed,
    /// plus any leftover compaction temporaries.
    ///
    /// <para>
    /// Deletion is gated on a live check of the index rather than on a marker alone. That makes
    /// the operation self-validating: whatever state a crashed or half-finished run left behind,
    /// a pack is only unlinked once the index provably no longer points into it. It also makes
    /// this the recovery path — packs orphaned by a run that died between copying forward and
    /// retiring are picked up here without any journal to replay.
    /// </para>
    /// </summary>
    public async Task<GcPurgeResult> PurgeObsoletePacksAsync(TimeSpan drainWindow, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        var deleted = 0;
        var stillDraining = 0;
        long freed = 0;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // "Nothing in the index references this pack" proves nothing when the index is known
            // to be incomplete — that is how a purge deleted a live pack in audit E6.
            if (IsDegraded)
            {
                Logger.LogError("Bucket {Bucket}: pack purge REFUSED because the bucket is degraded ({Reason}); run an index rebuild", _bucketName, RefusalReason());
                return new GcPurgeResult(0, 0, 0) { BucketsRefused = 1, RefusedBuckets = [_bucketName] };
            }

            // Compaction temporaries are never referenced by anything.
            foreach (var tmp in Directory.EnumerateFiles(_directory, $"{Path.GetFileName(_dataFilePrefix)}-*{CompactionTempSuffix}"))
            {
                if (!tmp.EndsWith(CompactionTempSuffix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(tmp) < drainWindow)
                {
                    stillDraining++;
                    continue;
                }

                TryDeleteFile(tmp);
            }

            var index = await SnapshotIndexAsync(ct).ConfigureAwait(false);
            var referencedPacks = index.Values.Select(static e => e.FileNo).ToHashSet();

            // A handler that has not appended yet has no append target of its own; the pack it
            // would adopt is never purged as unreferenced (typically the empty successor a seal
            // created).
            var appendFileNo = _currentFileNumber != int.MinValue
                ? _currentFileNumber
                : AdoptableAppendPack(EnumeratePackFileNumbers(includeRetired: false));
            var cutoff = DateTime.UtcNow - drainWindow;
            var packNumbers = EnumeratePackFileNumbers(includeRetired: true).ToArray();

            // A sealed marker whose pack is gone: a crash between writing a compaction output's
            // marker and publishing the output, or a pack removed by hand. Under the write lock no
            // marker is ever in that state legitimately, so it goes, and its number is free again.
            foreach (var marker in Directory.EnumerateFiles(_directory, $"{Path.GetFileName(_dataFilePrefix)}-*{SealedMarkerSuffix}").ToArray())
            {
                var number = marker.EndsWith(SealedMarkerSuffix, StringComparison.OrdinalIgnoreCase) ? ParsePackFileNumber(marker) : -1;
                if (number >= 0 && !File.Exists(PackFilePath(number)))
                    TryDeleteFile(marker);
            }

            // "Nothing references this pack" is only evidence of garbage if the index that was
            // consulted actually loaded. A corrupt or missing segment is skipped silently on
            // open, which leaves an empty index that would otherwise condemn every pack in the
            // bucket. Retirement markers stay trustworthy — one is only written after an index
            // swap committed — so those are still honoured; unmarked packs are left for a
            // rebuild to explain.
            var indexLooksUsable = index.Count > 0 || packNumbers.Length == 0;

            foreach (var fileNo in packNumbers)
            {
                ct.ThrowIfCancellationRequested();

                if (fileNo == appendFileNo || referencedPacks.Contains(fileNo))
                    continue;

                var packPath   = PackFilePath(fileNo);
                var markerPath = RetiredMarkerPath(fileNo);
                var hasMarker  = File.Exists(markerPath);

                if (!hasMarker && !indexLooksUsable)
                {
                    stillDraining++;
                    continue;
                }

                // With a marker the drain clock starts at retirement; without one this is an
                // orphan, and its own mtime is the only evidence of when it stopped changing.
                var referenceTime = hasMarker
                    ? File.GetLastWriteTimeUtc(markerPath)
                    : File.GetLastWriteTimeUtc(packPath);

                if (referenceTime > cutoff)
                {
                    stillDraining++;
                    continue;
                }

                long size;
                try { size = new FileInfo(packPath).Length; }
                catch { size = 0; }

                TryDeleteFile(packPath);
                if (hasMarker)
                    TryDeleteFile(markerPath);

                // The sealed marker goes only once the pack is gone, so a pack that could not be
                // deleted keeps it and is never adopted as an append target.
                if (!File.Exists(packPath))
                    TryDeleteFile(SealedMarkerPath(fileNo));

                if (!File.Exists(packPath))
                {
                    deleted++;
                    freed += size;
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }

        DrainRetiredSegments();
        return new GcPurgeResult(deleted, freed, stillDraining);
    }

    // -----------------------------------------------------------------------
    // Verification (read-only)

    /// <summary>Whether the index resolves <paramref name="hash"/>. Reads no pack bytes.</summary>
    public async Task<bool> ContainsAsync(Hash32 hash)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);
        return TryFindInIndex(hash, out var entry) && !IsDoomed(hash, entry);
    }

    /// <summary>
    /// The hashes among <paramref name="hashes"/> this bucket cannot serve, decided without
    /// reading a single pack entry: not indexed, or indexed into a pack that does not exist or
    /// ends before the entry does. One bloom/segment lookup per hash and one file-length lookup
    /// per pack referenced.
    /// </summary>
    /// <remarks>
    /// Cheap enough to run over every chunk of a release on every publish, which is what it is
    /// for: finding catalogued objects the store has lost (audit F13) before a client is told it
    /// need not upload them. It cannot see damage <em>inside</em> an entry — that takes a read,
    /// and is what the read path, the ingest validator and the verify job are for.
    /// </remarks>
    public async Task<List<Hash32>> FindNotStoredAsync(IEnumerable<Hash32> hashes, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        var packLengths = new Dictionary<int, long>();
        var notStored = new List<Hash32>();

        foreach (var hash in hashes)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryFindInIndex(hash, out var entry) &&
                (!await RecheckSegmentFilesAsync().ConfigureAwait(false) || !TryFindInIndex(hash, out entry)))
            {
                // With a segment that did not load, a miss is not evidence of loss: the hash may
                // be in that segment. Reporting it would cost the object its catalogue row on
                // nothing but a sharing violation. The read path still checks it in full.
                if (_unloadedSegments.IsEmpty)
                    notStored.Add(hash);
                continue;
            }

            // Condemned by a reclaim in progress: the bytes are about to go, so the object must be
            // uploaded again (which stores a fresh copy) rather than relied on.
            if (IsDoomed(hash, entry))
            {
                notStored.Add(hash);
                continue;
            }

            if (!packLengths.TryGetValue(entry.FileNo, out var packLength))
            {
                var info = new FileInfo(PackFilePath(entry.FileNo));
                packLength = info.Exists ? info.Length : -1;
                packLengths[entry.FileNo] = packLength;
            }

            if (packLength < 0 || entry.Offset < 0 || entry.Offset + entry.Length > packLength)
                notStored.Add(hash);
        }

        return notStored;
    }

    /// <summary>
    /// Reads every entry of every pack the bucket uses, verifies its checksum, decompresses it
    /// and re-derives its key (BLAKE3 of the content for chunks, the embedded file hash for file
    /// definitions), then checks that every index entry points at a valid entry with that key.
    /// Modifies nothing: loading the bucket only detects crash damage, it does not repair it.
    /// </summary>
    public async Task<StoreVerifyBucketReport> VerifyAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await EnsureIndexLoadedAsync().ConfigureAwait(false);

        var findings = new List<StoreVerifyFinding>();
        foreach (var reason in DegradedReasons)
            findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.DegradedBucket, null, null, reason));
        if (findings.Count == 0 && _monitor.IsDegraded(_bucketName))
            findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.DegradedBucket, null, null, "flagged degraded earlier in this process; run a rebuild"));

        var index = await SnapshotIndexAsync(ct).ConfigureAwait(false);

        // Every live pack, plus any pack the index references (a retired one, if something is off).
        var packNumbers = EnumeratePackFileNumbers(includeRetired: false)
            .Concat(index.Values.Select(static e => e.FileNo))
            .Distinct()
            .Order()
            .ToArray();

        var valid = new Dictionary<(int FileNo, long Offset), (long Length, Hash32? Key)>();
        var damaged = new List<(int FileNo, long Offset, long Length, string Problem)>();
        var packLengths = new Dictionary<int, long>();
        long entries = 0, bytes = 0;

        foreach (var fileNo in packNumbers)
        {
            ct.ThrowIfCancellationRequested();

            var path = PackFilePath(fileNo);
            if (!File.Exists(path))
                continue; // index references to it are reported as missing below

            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            var length = RandomAccess.GetLength(handle);
            packLengths[fileNo] = length;
            bytes += length;

            await foreach (var item in PackFileEntry.ScanAsync(handle, 0, length, decompress: true, ct).ConfigureAwait(false))
            {
                if (!item.IsValid)
                {
                    damaged.Add((fileNo, item.Offset, item.Length, item.Problem!));
                    continue;
                }

                entries++;
                Hash32? key;
                try
                {
                    key = _computeHash(item.Data);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException or EndOfStreamException or ArgumentException)
                {
                    key = null;
                    findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.UnkeyableEntry, null,
                        $"{Path.GetFileName(path)}@{item.Offset}+{item.Length}", $"valid entry whose payload cannot be keyed ({ex.Message})"));
                }

                valid[(fileNo, item.Offset)] = (item.Length, key);
            }
        }

        var damagedReferenced = new HashSet<(int, long)>();
        foreach (var (hash, entry) in index)
        {
            var location = $"{Path.GetFileName(PackFilePath(entry.FileNo))}@{entry.Offset}+{entry.Length}";

            if (valid.TryGetValue((entry.FileNo, entry.Offset), out var found))
            {
                if (found.Length != entry.Length)
                {
                    findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.CorruptObject, hash.ToHexString(), location,
                        $"index length {entry.Length} does not match the entry's length {found.Length}"));
                }
                else if (found.Key is { } key && key != hash)
                {
                    findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.MisdirectedObject, hash.ToHexString(), location,
                        $"the entry's content hashes to {key.ToHexString()}; a read returns another object's bytes"));
                }

                continue;
            }

            var hit = damaged.FirstOrDefault(d => d.FileNo == entry.FileNo && entry.Offset >= d.Offset && entry.Offset < d.Offset + d.Length);
            if (hit.Problem is not null)
            {
                damagedReferenced.Add((hit.FileNo, hit.Offset));
                findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.CorruptObject, hash.ToHexString(), location, hit.Problem));
            }
            else if (!packLengths.TryGetValue(entry.FileNo, out var packLength) || entry.Offset + entry.Length > packLength)
            {
                findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.MissingObject, hash.ToHexString(), location,
                    packLengths.ContainsKey(entry.FileNo) ? "the entry lies beyond the end of the pack" : "the pack does not exist"));
            }
            else
            {
                findings.Add(new StoreVerifyFinding(_bucketName, StoreVerifyFindingKinds.CorruptObject, hash.ToHexString(), location,
                    "the index points inside another entry, not at an entry boundary"));
            }
        }

        // Records the load-time tail validation dropped: the index no longer resolves them, but the
        // objects were stored once and are now unreadable — exactly what a verify has to name.
        foreach (var (hash, (location, problem, beyondEnd)) in _droppedAtLoad)
        {
            if (index.ContainsKey(hash))
                continue;

            findings.Add(new StoreVerifyFinding(_bucketName, beyondEnd ? StoreVerifyFindingKinds.MissingObject : StoreVerifyFindingKinds.CorruptObject,
                hash.ToHexString(), location, $"index-log record dropped when the bucket was opened: {problem}"));
            foreach (var d in damaged.Where(d => location.StartsWith(Path.GetFileName(PackFilePath(d.FileNo)) + "@" + d.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + "+", StringComparison.Ordinal)))
                damagedReferenced.Add((d.FileNo, d.Offset));
        }

        foreach (var (fileNo, offset, length, problem) in damaged)
        {
            if (!damagedReferenced.Contains((fileNo, offset)))
            {
                var pendingTail = _pending.PackFileNo == fileNo && _pending.PackTruncateTo == offset && packLengths.GetValueOrDefault(fileNo) == offset + length;
                findings.Add(new StoreVerifyFinding(_bucketName, pendingTail ? StoreVerifyFindingKinds.PendingTailRepair : StoreVerifyFindingKinds.DamagedRange, null,
                    $"{Path.GetFileName(PackFilePath(fileNo))}@{offset}+{length}", $"{problem} (not referenced by the index)"));
            }
        }

        return new StoreVerifyBucketReport(_bucketName, entries, bytes, findings);
    }

    // -----------------------------------------------------------------------
    // Stats helpers

    /// <summary>
    /// Returns a snapshot of all index entries from the hot log dictionary.
    /// Does not include segment entries.
    /// </summary>
    public Dictionary<Hash32, (int fileNo, long offset, int length)> GetIndexSnapshot()
    {
        return _logDict.ToDictionary(
            static kvp => kvp.Key,
            static kvp => (kvp.Value.FileNo, kvp.Value.Offset, kvp.Value.Length));
    }

    /// <summary>
    /// Returns the total chunk count across the hot log and all loaded segments.
    /// </summary>
    public int GetTotalChunkCount()
    {
        var count = _logEntryCount;
        foreach (var seg in _segments.Entries)
            count += seg.Segment.EntryCount;
        return count;
    }

    public int CountDataFiles()
    {
        var pattern = $"{Path.GetFileName(_dataFilePrefix)}-*.pack";
        return Directory.EnumerateFiles(_directory, pattern).Count();
    }

    public int GetEstimatedUncompressedSize((int fileNo, long offset, int length) entry)
    {
        try
        {
            var path = $"{_dataFilePrefix}-{entry.fileNo}.pack";
            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                options: FileOptions.RandomAccess);
            return PackFileEntry.ReadUncompressedLength(fs.SafeFileHandle, entry.offset);
        }
        catch
        {
            return 0;
        }
    }

    // -----------------------------------------------------------------------
    // LRU cache integration

    internal bool TryAcquireLease()
    {
        // Atomically increment the lease count only when the handler has not
        // been marked for dispose (state >= 0).  Spins on contention.
        while (true)
        {
            var current = Volatile.Read(ref _state);
            if (current < 0) // int.MinValue sentinel — dispose requested
                return false;

            if (Interlocked.CompareExchange(ref _state, current + 1, current) == current)
                return true;
        }
    }

    internal void ReleaseLease()
        => Interlocked.Decrement(ref _state);

    internal bool IsIdle => Volatile.Read(ref _state) == 0;

    /// <summary>
    /// Atomically transitions the handler from idle (state == 0) to the
    /// dispose-requested sentinel (int.MinValue).  Returns true only when
    /// the CAS succeeds, guaranteeing that no lease is active and no new
    /// lease can be acquired afterwards.
    /// </summary>
    internal bool TryMarkForDispose()
        => Interlocked.CompareExchange(ref _state, int.MinValue, 0) == 0;

    // -----------------------------------------------------------------------
    // Pack file management

    private async Task<FileStream> GetWritableDataFileAsync()
    {
        if (_currentFileNumber == int.MinValue || _currentStream is null)
        {
            await OpenCurrentWritableFileAsync().ConfigureAwait(false);
            return _currentStream!;
        }

        if (_currentStreamLength >= _maxPackFileSize)
        {
            _currentStream.Dispose();
            _currentStream = null;

            // A full pack is never appended to again; marking it makes that survive a reopen, so
            // the successor may take the lowest free number.
            await SealPackUnderLockAsync(_currentFileNumber).ConfigureAwait(false);
            _currentFileNumber = AllocatePackFileNumberUnderLock();
            await OpenSpecificWritableFileAsync(_currentFileNumber).ConfigureAwait(false);
        }

        if (_currentStream is null || !_currentStream.CanWrite)
            await OpenSpecificWritableFileAsync(_currentFileNumber).ConfigureAwait(false);

        return _currentStream!;
    }

    /// <summary>
    /// Picks the append target of a bucket that has not appended yet. Must be called under
    /// <see cref="_writeLock"/>.
    /// </summary>
    private async Task OpenCurrentWritableFileAsync()
    {
        // A retired pack is scheduled for deletion and a sealed one is closed for appends, so
        // neither is ever adopted, whatever its number (AdoptableAppendPack).
        var adopt = AdoptableAppendPack(EnumeratePackFileNumbers(includeRetired: false));

        if (adopt != int.MinValue && new FileInfo(PackFilePath(adopt)).Length >= _maxPackFileSize)
        {
            // Full but unsealed: a store written before sealed markers existed, or a crash between
            // the last append and the rollover. Seal it now, as the rollover would have.
            await SealPackUnderLockAsync(adopt).ConfigureAwait(false);
            adopt = int.MinValue;
        }

        _currentFileNumber = adopt != int.MinValue ? adopt : AllocatePackFileNumberUnderLock();
        await OpenSpecificWritableFileAsync(_currentFileNumber).ConfigureAwait(false);
    }

    /// <summary>
    /// The pack a bucket appends to when it has no append target in memory: the highest-numbered
    /// of <paramref name="liveNumbers"/> (non-retired packs) without a <c>.sealed</c> marker, or
    /// <see cref="int.MinValue"/> when every live pack is sealed. On a store written before
    /// markers existed this is the highest live pack, the rule that applied then.
    /// </summary>
    private int AdoptableAppendPack(IEnumerable<int> liveNumbers)
        => liveNumbers.Where(n => !File.Exists(SealedMarkerPath(n))).DefaultIfEmpty(int.MinValue).Max();

    /// <summary>
    /// Marks <paramref name="fileNo"/> as never to be appended to again, durably (temp file, flush,
    /// atomic rename, directory flush). Must be called under <see cref="_writeLock"/>.
    /// </summary>
    private Task SealPackUnderLockAsync(int fileNo, CancellationToken ct = default)
        => DurableFile.WriteAsync(
            SealedMarkerPath(fileNo),
            System.Text.Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O")),
            ct);

    /// <summary>
    /// Reserves the next unused pack file number for this bucket.
    /// Must be called under <see cref="_writeLock"/> — it is the single arbiter between the
    /// append path's 4 GiB rollover and compaction's fresh output files.
    /// </summary>
    private int AllocatePackFileNumberUnderLock()
    {
        // Lowest free rather than highest-plus-one, so the numbers a merge frees are handed out
        // again and a bucket's file names stay in a range the size of its pack count however
        // many times it is consolidated. Monotonic numbering would climb for the life of the
        // store, which is a lot of digits to describe two files. A lower number than the sealed
        // and full packs is safe for the append target, because those carry .sealed markers and
        // are never adopted again (AdoptableAppendPack).
        //
        // A number counts as free only once its pack, its retirement and sealed markers and any
        // half-written compaction output have all gone. A sealed marker without a pack (a crash
        // before an output was published) keeps its number taken until the purge removes it:
        // reusing it would make a new append target look sealed after the next reopen.
        //
        // For a retired pack that is after the drain window has elapsed and PurgeObsoletePacksAsync has unlinked it — the same moment the design
        // already accepts that no reader can still be holding an address into it.
        var taken = new HashSet<int>(EnumeratePackFileNumbers(includeRetired: true));

        foreach (var pattern in new[] { $"-*{CompactionTempSuffix}", $"-*{SealedMarkerSuffix}" })
        foreach (var file in Directory.EnumerateFiles(_directory, Path.GetFileName(_dataFilePrefix) + pattern))
        {
            // Exact suffix only: a pattern can over-match on Windows short names.
            var number = file.EndsWith(CompactionTempSuffix, StringComparison.OrdinalIgnoreCase) || file.EndsWith(SealedMarkerSuffix, StringComparison.OrdinalIgnoreCase)
                ? ParsePackFileNumber(file)
                : -1;
            if (number >= 0)
                taken.Add(number);
        }

        var candidate = 0;
        while (taken.Contains(candidate) || _reservedFileNumbers.Contains(candidate) || candidate == _currentFileNumber)
            candidate++;

        _reservedFileNumbers.Add(candidate);
        return candidate;
    }

    /// <summary>
    /// Gives an allocated number back when its pack never materialised, so a failed compaction
    /// does not burn the number until the process restarts.
    /// </summary>
    private async Task ReleaseFileNumberAsync(int fileNo)
    {
        await _writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _reservedFileNumbers.Remove(fileNo);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Pack file numbers present in this bucket's directory, optionally including files that
    /// carry a retirement marker.
    /// </summary>
    private IEnumerable<int> EnumeratePackFileNumbers(bool includeRetired)
    {
        var pattern = $"{Path.GetFileName(_dataFilePrefix)}-*.pack";

        foreach (var path in Directory.EnumerateFiles(_directory, pattern))
        {
            // EnumerateFiles patterns can over-match on Windows short names; require the
            // exact extension so a sidecar never gets mistaken for a pack.
            if (!path.EndsWith(".pack", StringComparison.OrdinalIgnoreCase))
                continue;

            var no = ParsePackFileNumber(path);
            if (no < 0)
                continue;

            if (!includeRetired && File.Exists(RetiredMarkerPath(no)))
                continue;

            yield return no;
        }
    }

    private string PackFilePath(int fileNo) => $"{_dataFilePrefix}-{fileNo}.pack";

    private string RetiredMarkerPath(int fileNo) => $"{_dataFilePrefix}-{fileNo}{RetiredMarkerSuffix}";

    private string SealedMarkerPath(int fileNo) => $"{_dataFilePrefix}-{fileNo}{SealedMarkerSuffix}";

    private Task OpenSpecificWritableFileAsync(int fileNumber)
    {
        var path = $"{_dataFilePrefix}-{fileNumber}.pack";

        // FileMode.Append creates the file, so from here the number is accounted for on disk and
        // no longer needs a reservation to keep it out of the allocator's reach.
        _reservedFileNumbers.Remove(fileNumber);

        _currentStream?.Dispose();
        _currentStream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 128 * 1024,
            options: FileOptions.Asynchronous);
        _currentStreamLength = _currentStream.Length;
        return Task.CompletedTask;
    }

    private static int ParsePackFileNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dash = name.LastIndexOf('-');
        if (dash < 0) return -1;
        return int.TryParse(name[(dash + 1)..], out var n) ? n : -1;
    }

    // -----------------------------------------------------------------------
    // Helpers

    private void DisposeAndClearSegments()
    {
        var old = _segments;
        _segments = SegmentList.Empty;
        foreach (var entry in old.Entries)
            RetireSegment(entry.Segment);
    }

    /// <summary>
    /// Hands a segment that is no longer part of the published list to the deferred disposer.
    /// Never dispose a segment inline: a lock-free reader may be mid-lookup inside it.
    /// </summary>
    private void RetireSegment(SortedIndexSegment segment)
    {
        _retiredSegments.Enqueue((segment, DateTime.UtcNow.Add(SegmentDisposalGrace).Ticks));
        DrainRetiredSegments();
    }

    /// <summary>
    /// Disposes segments whose grace period has elapsed. Cheap enough to call on any
    /// write-path transition; the queue is empty in the steady state.
    /// </summary>
    private void DrainRetiredSegments()
    {
        var now = DateTime.UtcNow.Ticks;

        while (_retiredSegments.TryPeek(out var head) && head.DueTicks <= now)
        {
            if (!_retiredSegments.TryDequeue(out var due))
                break;

            try { due.Segment.Dispose(); }
            catch { /* best-effort: the mapping goes away with the process anyway */ }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch { /* best-effort */ }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(IndexedPackFileHandler));
    }

    // -----------------------------------------------------------------------
    // IDisposable

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CloseLogAppendStream();
        DisposeAndClearSegments();

        _currentStream?.Dispose();
        _currentStream = null;

        _writeLock.Dispose();
        _initLock.Dispose();
    }

    // -----------------------------------------------------------------------
    // Inner types

    /// <summary>
    /// Repairs found while loading the bucket that have not been written to disk yet.
    /// Mutated during initialization and under <see cref="_writeLock"/> only.
    /// </summary>
    private sealed class PendingRepairState
    {
        /// <summary>The append pack could not be read at load; validate before the next append.</summary>
        public bool TailValidationOutstanding;

        /// <summary>The on-disk log differs from the validated in-memory view.</summary>
        public bool RewriteLog;

        /// <summary>A degraded reason that must be persisted before the log is rewritten.</summary>
        public string? PersistDegradedReason;

        /// <summary>Pack whose torn tail is to be cut, or -1.</summary>
        public int PackFileNo = -1;

        /// <summary>The pack length the truncation decision was based on.</summary>
        public long PackExpectedLength;

        /// <summary>Where the torn tail starts.</summary>
        public long PackTruncateTo;

        /// <summary>Human-readable descriptions, reported once the repairs are durable.</summary>
        public List<string> Descriptions { get; } = [];

        public bool HasWork => TailValidationOutstanding || RewriteLog || PersistDegradedReason is not null || PackFileNo >= 0 || Descriptions.Count > 0;
    }

    /// <summary>A loaded segment, its file path, and its optional bloom filter.</summary>
    private sealed class SegmentEntry
    {
        public string SegmentPath { get; }
        public SortedIndexSegment Segment { get; }
        public PackIndexBloomFilter? Bloom { get; }

        public SegmentEntry(string segmentPath, SortedIndexSegment segment, PackIndexBloomFilter? bloom)
        {
            SegmentPath = segmentPath;
            Segment     = segment;
            Bloom       = bloom;
        }
    }

    /// <summary>
    /// Immutable snapshot of all loaded segments, ordered newest-first.
    /// Swapped atomically via the volatile <see cref="_segments"/> field.
    /// </summary>
    private sealed class SegmentList
    {
        public static readonly SegmentList Empty = new(Array.Empty<SegmentEntry>());

        public IReadOnlyList<SegmentEntry> Entries { get; }

        public SegmentList(SegmentEntry[] entries) => Entries = entries;

        public SegmentList Prepend(SegmentEntry entry)
        {
            var arr = new SegmentEntry[Entries.Count + 1];
            arr[0] = entry;
            for (var i = 0; i < Entries.Count; i++)
                arr[i + 1] = Entries[i];
            return new SegmentList(arr);
        }
    }
}
