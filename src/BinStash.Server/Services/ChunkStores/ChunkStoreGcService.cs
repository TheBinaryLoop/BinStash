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

using System.Text.Json;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Services.Ingest;
using BinStash.Server.Services.Reachability;
using BinStash.Server.Services.ReleaseUpgrade;
using HotChocolate.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Services.ChunkStores;

/// <summary>
/// Raised when a run cannot establish what is reachable and must stop without collecting.
/// </summary>
public sealed class GcAbortedException : Exception
{
    public GcAbortedException(string message) : base(message) { }
}

/// <summary>
/// Online mark-and-sweep garbage collection for a chunk store.
///
/// <para>
/// The store is content-addressed and deduplicated across tenants, so nothing local tells you
/// whether a chunk is still needed — only a walk of every release that could reach it does.
/// That walk necessarily races the ingest traffic it is walking. The mechanisms below make the
/// race safe without taking the store offline; the only lock is <see cref="GcIngestCoordinator"/>'s
/// per-store gate, held exclusively for one bucket's decision at a time (audit F07, F09):
/// </para>
/// <list type="number">
///   <item>
///     <strong>Watermarks.</strong> Each bucket's packs and their lengths are captured before
///     marking starts. Anything stored beyond them is newer than the run's view of the world and is
///     never a candidate, so an ingest that lands mid-run cannot be collected by it (F08).
///   </item>
///   <item>
///     <strong>Late roots.</strong> Releases finalized after the mark phase read the release list
///     register what they name; the sweep and the reclaim never act on a registered or marked
///     object, and the reclaim condemns its entries before compacting so a re-upload stores a
///     fresh copy.
///   </item>
///   <item>
///     <strong>Reversible quarantine.</strong> The sweep does not delete; it moves objects to a
///     tombstone that hides them from deduplication while leaving the bytes in place. New
///     ingests re-upload; in-flight ingests are repaired at finalize by
///     <see cref="IGcQuarantineService"/>. Bytes are dropped only after a retention window
///     during which every decision remains reversible.
///   </item>
///   <item>
///     <strong>Copy-forward reclaim.</strong> Pack files are never rewritten in place. Live
///     entries are copied to a new pack and the superseded file is retired, so a reader that
///     already resolved an address keeps reading valid bytes.
///   </item>
/// </list>
/// <para>
/// The design bias throughout is that reclaiming late costs disk and reclaiming early costs
/// data. Every ambiguous case is therefore resolved by deferring to the next run.
/// </para>
/// </summary>
public sealed class ChunkStoreGcService : IChunkStoreGcService
{
    /// <summary>Buckets processed between progress persists / subscription broadcasts.</summary>
    private const int BroadcastEveryBuckets = 128;

    /// <summary>Releases marked between progress persists / subscription broadcasts.</summary>
    private const int BroadcastEveryReleases = 25;

    /// <summary>
    /// Longest a phase may run without saying anything.
    ///
    /// <para>
    /// Count-based reporting cannot bound this on its own, because the cost of one unit varies by
    /// orders of magnitude between stores. A wall-clock floor is what makes "the run has not told
    /// me anything for minutes" impossible regardless of the shape of the data.
    /// </para>
    /// </summary>
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromSeconds(3);

    /// <summary>Tombstones inserted or deleted per database round trip.</summary>
    private const int DbBatchSize = 1000;

    /// <summary>
    /// Cap on distinct warnings recorded against a run. A store-wide problem produces the same
    /// warning once per bucket, and a thousand copies of one line is not more informative.
    /// </summary>
    private const int MaxReportedWarnings = 20;

    private readonly IServiceProvider _services;
    private readonly IOptions<GarbageCollectionOptions> _options;
    private readonly ITopicEventSender _eventSender;
    private readonly ILogger<ChunkStoreGcService> _logger;
    private readonly GcIngestCoordinator _coordinator;
    private readonly TimeProvider _time;

    public ChunkStoreGcService(
        IServiceProvider services,
        IOptions<GarbageCollectionOptions> options,
        ITopicEventSender eventSender,
        ILogger<ChunkStoreGcService> logger,
        GcIngestCoordinator coordinator,
        TimeProvider? timeProvider = null)
    {
        _services = services;
        _options = options;
        _eventSender = eventSender;
        _logger = logger;
        _coordinator = coordinator;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Test seam: awaited at the points where a run's decisions can race ingest — after the mark
    /// phase read the release list (<see cref="GcPhasePoint.AfterReleaseListRead"/>), after the
    /// sweep (<see cref="GcPhasePoint.AfterSweep"/>), before a bucket's reclaim decision
    /// (<see cref="GcPhasePoint.BeforeReclaimDecision"/>) and after it, once its gate is released
    /// and before the compaction (<see cref="GcPhasePoint.BeforeCompaction"/>). Never set in
    /// production; lets tests interleave ingest deterministically, with barriers instead of sleeps.
    /// </summary>
    internal Func<GcPhasePoint, GcBucketId?, Task>? PhaseHook { get; set; }

    private Task HookAsync(GcPhasePoint point, GcBucketId? bucket = null)
        => PhaseHook is { } hook ? hook(point, bucket) : Task.CompletedTask;

    public async Task ExecuteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
        var storageFactory = scope.ServiceProvider.GetRequiredService<IChunkStoreStorageFactory>();

        var job = await db.BackgroundJobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            _logger.LogError("GC job {JobId} not found", jobId);
            return;
        }

        if (job.Status is BackgroundJobStatus.Cancelled)
        {
            _logger.LogInformation("GC job {JobId} was cancelled before starting", jobId);
            return;
        }

        var jobData = JsonSerializer.Deserialize<ChunkStoreGcJobData>(job.JobData ?? "{}");
        var progress = new ChunkStoreGcProgressData();

        if (jobData is null)
        {
            await FailAsync(db, job, null, progress, "Invalid JobData payload.", cancellationToken);
            return;
        }

        var store = await db.ChunkStores.FindAsync([jobData.ChunkStoreId], cancellationToken);
        if (store is null)
        {
            await FailAsync(db, job, jobData, progress, $"ChunkStore {jobData.ChunkStoreId} not found.", cancellationToken);
            return;
        }

        var storage = storageFactory.Create(store);
        var collector = storage.GarbageCollector;
        if (collector is null)
        {
            await FailAsync(db, job, jobData, progress,
                $"Chunk store backend '{store.Type}' does not support online garbage collection.", cancellationToken);
            return;
        }

        GarbageCollectionOptions options;
        try
        {
            options = BuildOptions(jobData);
        }
        catch (ArgumentException ex)
        {
            // Refused before anything ran. Failing the job (rather than throwing out of here) is
            // what keeps it from staying Pending, which would block every later maintenance job
            // on the store and re-queue it on every restart.
            await FailAsync(db, job, jobData, progress, $"Invalid garbage-collection settings: {ex.Message}", cancellationToken);
            _logger.LogError("GC job {JobId} refused: {Reason}", jobId, ex.Message);
            return;
        }

        var runId = job.Id;
        var startedAt = _time.GetUtcNow();

        var spillRoot = System.IO.Path.Combine(collector.WorkingDirectory, $"run-{runId:N}");
        using var marks = new GcMarkSet(spillRoot);

        job.Status = BackgroundJobStatus.Running;
        job.StartedAt = startedAt;
        progress.Phase = ChunkStoreGcPhases.Snapshot;
        job.ProgressData = JsonSerializer.Serialize(progress);
        await db.SaveChangesAsync(cancellationToken);
        await BroadcastAsync(job, jobData, progress, cancellationToken);

        GcRunRoots? lateRoots = null;

        try
        {
            var watermarks = await SnapshotWatermarksAsync(
                new GcRunContext(db, job, jobData, progress, store.Id, storage, collector, options, runId, startedAt, null!), cancellationToken);

            // Registered before the release list is read: every finalize from here on registers the
            // objects its release names with this run, and those in flight right now are copied in.
            lateRoots = await _coordinator.StartRunAsync(store.Id, cancellationToken);
            var ctx = new GcRunContext(db, job, jobData, progress, store.Id, storage, collector, options, runId, startedAt, lateRoots);

            // Each transition is announced as it happens rather than at the next interval. The
            // previous phase's counters stop meaning anything the moment the phase changes, so a
            // transition that waits to be reported leaves the operator reading stale numbers —
            // and reading them as "stuck", because they are the last thing that moved.
            ctx.Progress.Phase = ChunkStoreGcPhases.Mark;
            await PersistProgressAsync(ctx, cancellationToken);

            var releaseHashes = await MarkAsync(ctx, marks, cancellationToken);
            marks.Flush();

            ctx.Progress.Phase = ChunkStoreGcPhases.Sweep;
            await PersistProgressAsync(ctx, cancellationToken);

            await SweepAsync(ctx, marks, watermarks, cancellationToken);
            await SweepReleasePackagesAsync(ctx, releaseHashes, cancellationToken);
            await HookAsync(GcPhasePoint.AfterSweep);

            if (!options.SkipReclaim)
            {
                // A dry run walks the same decisions without making them, so it reports what a
                // real run would reclaim (counted as reclaimed, like quarantine is counted).
                ctx.Progress.Phase = ChunkStoreGcPhases.Reclaim;
                await PersistProgressAsync(ctx, cancellationToken);

                await ReclaimAsync(ctx, marks, cancellationToken);
            }

            progress.Phase = ChunkStoreGcPhases.Completed;
            job.Status = BackgroundJobStatus.Completed;
            job.CompletedAt = _time.GetUtcNow();
            job.ProgressData = JsonSerializer.Serialize(progress);

            // Same re-attach as PersistProgressAsync, and this is the one that matters most: a
            // terminal status that fails to persist leaves the job Running for ever. The startup
            // resume then re-queues it on every restart, and the "is this store busy" guard
            // blocks every later collection and rebuild against the store.
            db.BackgroundJobs.Update(job);
            await db.SaveChangesAsync(CancellationToken.None);
            await BroadcastAsync(job, jobData, progress, CancellationToken.None);

            // The mode leads, because the counts alone do not carry it. A dry run reports the
            // same "quarantined N objects" as a real one — it counts what it would have done
            // without writing a tombstone — so a log line without the mode cannot be read at all
            // without going back to the job's payload to find out whether anything happened.
            var mode = options.DryRun
                ? "DRY RUN, nothing changed"
                : options.SkipReclaim
                    ? "quarantine only, nothing destroyed"
                    : "full run";

            _logger.LogInformation(
                "GC job {JobId} completed for chunk store {ChunkStoreId} [{Mode}]: quarantined {Quarantined} object(s) ({QuarantinedBytes} B), " +
                "reclaimed {Reclaimed} object(s) ({ReclaimedBytes} B of dead entries), compacted {Packs} pack(s), " +
                "deleted {Deleted} pack file(s) returning {PackBytesDeleted} B to the filesystem",
                jobId, store.Id, mode, progress.QuarantinedObjects, progress.QuarantinedBytes,
                progress.ReclaimedObjects, progress.ReclaimedBytes, progress.PacksCompacted,
                progress.PacksDeleted, progress.PackBytesDeleted);
        }
        catch (OperationCanceledException)
        {
            job.Status = BackgroundJobStatus.Cancelled;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.ProgressData = JsonSerializer.Serialize(progress);
            db.BackgroundJobs.Update(job);
            await db.SaveChangesAsync(CancellationToken.None);
            await BroadcastAsync(job, jobData, progress, CancellationToken.None);
            _logger.LogInformation("GC job {JobId} cancelled during phase {Phase}", jobId, progress.Phase);
        }
        catch (GcAbortedException ex)
        {
            // A deliberate abort: the run could not establish what is reachable, so continuing
            // would mean guessing. Aborts happen in the mark phase, before anything is quarantined
            // or deleted.
            await FailAsync(db, job, jobData, progress, ex.Message, CancellationToken.None);
            _logger.LogError("GC job {JobId} aborted without collecting: {Reason}", jobId, ex.Message);
        }
        catch (Exception ex)
        {
            await FailAsync(db, job, jobData, progress, ex.ToString(), CancellationToken.None);
            _logger.LogError(ex, "GC job {JobId} failed with an unhandled exception", jobId);
        }
        finally
        {
            if (lateRoots is not null)
                _coordinator.EndRun(lateRoots);
            marks.DeleteSpillFiles();
        }
    }

    /// <summary>Everything a phase needs, so the phase signatures stay readable.</summary>
    private sealed record GcRunContext(
        BinStashDbContext Db,
        BackgroundJob Job,
        ChunkStoreGcJobData JobData,
        ChunkStoreGcProgressData Progress,
        Guid ChunkStoreId,
        IChunkStoreStorage Storage,
        IChunkStoreGarbageCollector Collector,
        GarbageCollectionOptions Options,
        Guid RunId,
        DateTimeOffset StartedAt,
        GcRunRoots LateRoots);

    /// <summary>
    /// The run's settings: every configured value, with the three per-run ones (retention
    /// override, dry run, quarantine only) taken from the job.
    /// </summary>
    /// <remarks>
    /// Copies the whole configuration rather than a hand-picked list. The list used to omit the
    /// compaction byte budget, the free-space reserve, the merge thresholds and sealing, so the
    /// settings an operator configured for those had no effect at all (audit F21).
    /// </remarks>
    /// <exception cref="ArgumentException">A value would make the run unsafe, e.g. a retention below the floor.</exception>
    internal GarbageCollectionOptions BuildOptions(ChunkStoreGcJobData jobData)
    {
        var options = _options.Value.Clone();

        if (jobData.RetentionHoursOverride is { } hours)
        {
            if (double.IsNaN(hours) || double.IsInfinity(hours) || hours > TimeSpan.MaxValue.TotalHours)
                throw new ArgumentOutOfRangeException(nameof(jobData.RetentionHoursOverride), "Retention hours must be a finite number.");
            options.RetentionWindow = TimeSpan.FromHours(hours);
        }

        options.DryRun = jobData.DryRun;
        options.SkipReclaim = jobData.SkipReclaim;

        options.Validate();
        return options;
    }

    // =======================================================================
    // Phase 1 — watermark

    /// <summary>
    /// Captures every live bucket's append position before anything is read.
    ///
    /// <para>
    /// This has to happen first and for all buckets. A watermark taken after marking began
    /// would admit objects the mark phase never had a chance to see, which is exactly the
    /// window an ingest running alongside the collector lands in.
    /// </para>
    /// </summary>
    private async Task<Dictionary<GcBucketId, GcBucketWatermark>> SnapshotWatermarksAsync(
        GcRunContext ctx, CancellationToken ct)
    {
        var buckets = EnumerateLiveBuckets(ctx.Collector).ToArray();
        var watermarks = new Dictionary<GcBucketId, GcBucketWatermark>(buckets.Length);

        ctx.Progress.TotalBuckets = buckets.Length;

        foreach (var bucket in buckets)
        {
            ct.ThrowIfCancellationRequested();
            watermarks[bucket] = await ctx.Collector.SnapshotWatermarkAsync(bucket, ct);
        }

        await PersistProgressAsync(ctx, ct);
        return watermarks;
    }

    private static IEnumerable<GcBucketId> EnumerateLiveBuckets(IChunkStoreGarbageCollector collector)
    {
        foreach (var category in new[] { GcObjectCategory.FileDefinition, GcObjectCategory.Chunk })
        {
            foreach (var prefix in collector.BucketPrefixes)
            {
                var bucket = new GcBucketId(category, prefix);
                if (collector.BucketHasData(bucket))
                    yield return bucket;
            }
        }
    }

    // =======================================================================
    // Phase 2 — mark

    /// <summary>
    /// Walks every release on the store to its file definitions, and every marked file
    /// definition to its chunks.
    ///
    /// <para>
    /// The walk is two passes rather than one for a reason of scale. Marking chunks directly
    /// per release would append each shared chunk once per release that contains it, and
    /// releases of the same product overlap almost entirely — the spill would be quadratic in
    /// release count. Deduplicating at the file-definition level first collapses that to
    /// roughly one emission per distinct file, which is proportional to the store rather than
    /// to its history.
    /// </para>
    /// </summary>
    /// <returns>The set of release-package hashes that are still referenced by a release row.</returns>
    /// <summary>How many broken releases are spelled out in a failure report; the rest are counted.</summary>
    private const int MaxUnreadableReleasesReported = 20;

    /// <summary>
    /// Refuses the run when any release could not be walked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A release whose definition is missing (a crash lost it), corrupt (it fails its content
    /// hash) or undecodable references an unknown set of objects. There is no conservative
    /// partial answer: "keep whatever it might reference" is every object in the store, so the
    /// only safe outcome is to collect nothing on this store. Other stores have their own runs and
    /// are unaffected.
    /// </para>
    /// <para>
    /// The run fails loudly (job status <c>Failed</c>, an error log per release, and one
    /// operator-facing message listing them) rather than skipping the release quietly, because a
    /// quietly skipped release is a release whose content the next run would delete.
    /// </para>
    /// </remarks>
    internal static void ThrowIfUnreadableReleases(IReadOnlyList<string> unreadable)
    {
        if (unreadable.Count == 0)
            return;

        var listed = string.Join(" | ", unreadable.Take(MaxUnreadableReleasesReported));
        var more = unreadable.Count > MaxUnreadableReleasesReported
            ? $" (and {unreadable.Count - MaxUnreadableReleasesReported} more)"
            : "";

        throw new GcAbortedException(
            $"{unreadable.Count} release(s) could not be walked, so what they reference is unknown: {listed}{more}. " +
            "Refusing to collect anything on this chunk store: every object those releases reach would be " +
            "treated as unreachable. Restore or repair their release definitions first.");
    }

    private async Task<HashSet<string>> MarkAsync(GcRunContext ctx, GcMarkSet marks, CancellationToken ct)
    {
        var releases = await ReleaseRootQueries.ForChunkStore(ctx.Db, ctx.ChunkStoreId).ToListAsync(ct);
        await HookAsync(GcPhasePoint.AfterReleaseListRead);
        var walker = new ReleaseReachabilityWalker(ctx.Storage, ctx.Collector);

        ctx.Progress.TotalReleases = releases.Count;
        var referencedPackages = new HashSet<string>(releases.Count, StringComparer.OrdinalIgnoreCase);

        // Releases whose definition is missing, corrupt or undecodable. What such a release
        // references is unknowable, so nothing can be proven unreachable and the run must not
        // collect anything (see ThrowIfUnreadableReleases). The walk still visits every other
        // release first, so the one failure report names every broken release at once instead
        // of one per run.
        var unreadable = new List<string>();

        // ---- Pass 1: releases -> file definitions -------------------------
        foreach (var release in releases)
        {
            ct.ThrowIfCancellationRequested();

            var packageHash = release.DefinitionChecksum.ToHexString();
            referencedPackages.Add(packageHash);

            IReadOnlyList<Hash32> fileHashes;
            try
            {
                fileHashes = await walker.ReadReferencedFileHashesAsync(release, ct);
            }
            catch (ReachabilityAbortedException ex)
            {
                _logger.LogError("GC run {RunId}: release {Release} cannot be walked: {Reason}",
                    ctx.RunId, release.Describe(), ex.Message);
                unreadable.Add(ex.Message);
                continue;
            }

            foreach (var fileHash in fileHashes)
                marks.Add(GcObjectCategory.FileDefinition, fileHash);

            ctx.Progress.MarkedReleases++;

            if (ctx.Progress.MarkedReleases % BroadcastEveryReleases == 0)
            {
                marks.Flush();
                await PersistProgressAsync(ctx, ct);
            }
        }

        ThrowIfUnreadableReleases(unreadable);

        marks.Flush();

        // Pass 1 reports every 25 releases, so it almost always ends mid-interval — leaving the
        // counter short of its own total. Settle it before the phase changes, or the last thing
        // the operator sees of marking is "3,175 / 3,185" frozen for the whole of pass 2.
        await PersistProgressAsync(ctx, ct);

        // ---- Pass 2: file definitions -> chunks ---------------------------
        var fileDefinitionPrefixes = marks.MarkedPrefixes(GcObjectCategory.FileDefinition).ToList();

        ctx.Progress.Phase = ChunkStoreGcPhases.Resolve;
        ctx.Progress.TotalFileDefinitionGroups = fileDefinitionPrefixes.Count;
        ctx.Progress.ProcessedFileDefinitionGroups = 0;

        // Announced before the first group rather than after the first interval: the transition
        // itself is the information, and it is the point at which the previous phase's numbers
        // stop meaning anything.
        await PersistProgressAsync(ctx, ct);

        var lastReport = DateTimeOffset.UtcNow;

        foreach (var prefix in fileDefinitionPrefixes)
        {
            ct.ThrowIfCancellationRequested();

            var bucket = new GcBucketId(GcObjectCategory.FileDefinition, prefix);
            var fileHashes = marks.LoadBucket(bucket);

            foreach (var fileHash in fileHashes)
            {
                ct.ThrowIfCancellationRequested();

                IReadOnlyList<Hash32> chunkHashes;
                try
                {
                    chunkHashes = await walker.ReadChunkHashesAsync(fileHash, ct);
                }
                catch (ReachabilityAbortedException ex)
                {
                    throw new GcAbortedException(
                        $"{ex.Message} Refusing to collect: its chunks would be treated as unreachable.");
                }

                foreach (var chunkHash in chunkHashes)
                    marks.Add(GcObjectCategory.Chunk, chunkHash);

                ctx.Progress.ResolvedFileDefinitions++;
            }

            marks.Flush();
            ctx.Progress.ProcessedFileDefinitionGroups++;

            // Throttled by time rather than by a count of groups. Groups vary enormously in how
            // much work they represent, so any fixed count either floods a cheap store with
            // round trips or leaves an expensive one silent for minutes — which is the failure
            // this phase was added to fix.
            var now = DateTimeOffset.UtcNow;
            if (now - lastReport >= ProgressReportInterval)
            {
                lastReport = now;
                await PersistProgressAsync(ctx, ct);
            }
        }

        await PersistProgressAsync(ctx, ct);
        return referencedPackages;
    }

    // =======================================================================
    // Phase 3 — sweep (quarantine)

    /// <summary>
    /// Quarantines every stored object the mark phase did not reach.
    ///
    /// <para>
    /// Nothing is deleted here. Each candidate gets a tombstone and loses its catalogue row in
    /// one transaction, which hides it from deduplication while its bytes stay readable. That
    /// is what makes the decision reversible: a release that turns out to need the object
    /// resurrects it, and an ingest that asks for it afterwards is simply told to upload it
    /// again.
    /// </para>
    /// </summary>
    private async Task SweepAsync(
        GcRunContext ctx,
        GcMarkSet marks,
        Dictionary<GcBucketId, GcBucketWatermark> watermarks,
        CancellationToken ct)
    {
        var processed = 0;
        var lastReport = DateTimeOffset.UtcNow;

        foreach (var (bucket, watermark) in watermarks)
        {
            ct.ThrowIfCancellationRequested();

            var marked = marks.LoadBucket(bucket);
            ctx.Progress.ReachableObjects += marked.Count;

            var candidates = new List<GcObjectRef>();

            await foreach (var stored in ctx.Collector.EnumerateBucketAsync(bucket, watermark, ct))
            {
                if (!marked.Contains(stored.Hash))
                    candidates.Add(stored);
            }

            if (candidates.Count > 0)
            {
                if (ctx.Options.DryRun)
                {
                    candidates.RemoveAll(c => ctx.LateRoots.Contains(bucket.Category, c.Hash));

                    // A real run skips objects an earlier run already quarantined; so must the report.
                    var hashes = candidates.Select(static c => c.Hash).ToList();
                    var already = new HashSet<Hash32>();
                    foreach (var batch in hashes.Chunk(DbBatchSize))
                    {
                        var list = batch.ToList();
                        already.UnionWith(await ctx.Db.ChunkStoreGcTombstones
                            .Where(t => t.ChunkStoreId == ctx.ChunkStoreId && t.Category == bucket.Category && list.Contains(t.Checksum))
                            .Select(t => t.Checksum)
                            .ToListAsync(ct));
                    }

                    candidates.RemoveAll(c => already.Contains(c.Hash));
                    ctx.Progress.QuarantinedObjects += candidates.Count;
                    ctx.Progress.QuarantinedBytes += candidates.Sum(static c => (long)c.Length);
                }
                else
                {
                    // The decision and its writes happen with no ingest step in flight (F07, F09).
                    // Objects a release finalized since the mark phase names are registered as late
                    // roots before that finalize lifts any quarantine: either they are registered
                    // now and excluded here, or they register after this section and the finalize's
                    // resurrection lifts what this section quarantined.
                    await using (await _coordinator.EnterCollectorSectionAsync(ctx.ChunkStoreId, ct))
                    {
                        candidates.RemoveAll(c => ctx.LateRoots.Contains(bucket.Category, c.Hash));
                        if (candidates.Count > 0)
                            await QuarantineAsync(ctx, bucket, candidates, ct);
                    }
                }
            }

            ctx.Progress.ProcessedBuckets = ++processed;

            // Buckets are wildly uneven — file-definition buckets are swept before chunk buckets
            // and are far cheaper — so a fixed count of buckets is a poor proxy for elapsed time.
            // The wall-clock floor bounds the silence; the count keeps cheap runs from chattering.
            var now = DateTimeOffset.UtcNow;
            if (processed % BroadcastEveryBuckets == 0 || now - lastReport >= ProgressReportInterval)
            {
                lastReport = now;
                await PersistProgressAsync(ctx, ct);
            }
        }

        await PersistProgressAsync(ctx, ct);
    }

    private async Task QuarantineAsync(
        GcRunContext ctx, GcBucketId bucket, List<GcObjectRef> candidates, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var eligibleAt = now + ctx.Options.RetentionWindow;

        foreach (var batch in candidates.Chunk(DbBatchSize))
        {
            ct.ThrowIfCancellationRequested();

            var hashes = batch.Select(static c => c.Hash).ToList();

            // Objects quarantined by an earlier run keep their original clock. Refreshing it
            // would mean a store collected on a schedule shorter than the retention window
            // could never reach the reclaim phase at all.
            var alreadyQuarantined = await ctx.Db.ChunkStoreGcTombstones
                .Where(t => t.ChunkStoreId == ctx.ChunkStoreId && t.Category == bucket.Category && hashes.Contains(t.Checksum))
                .Select(t => t.Checksum)
                .ToHashSetAsync(ct);

            var lengths = bucket.Category == GcObjectCategory.Chunk
                ? await ctx.Db.Chunks
                    .Where(c => c.ChunkStoreId == ctx.ChunkStoreId && hashes.Contains(c.Checksum))
                    .ToDictionaryAsync(c => c.Checksum, c => ((long)c.Length, c.CompressedLength), ct)
                : await ctx.Db.FileDefinitions
                    .Where(f => f.ChunkStoreId == ctx.ChunkStoreId && hashes.Contains(f.Checksum))
                    .ToDictionaryAsync(f => f.Checksum, f => (f.Length, 0), ct);

            var newTombstones = new List<ChunkStoreGcTombstone>(batch.Length);

            foreach (var candidate in batch)
            {
                if (alreadyQuarantined.Contains(candidate.Hash))
                    continue;

                // A candidate with no catalogue row is a pure orphan: bytes written by an ingest
                // whose database write never landed. Recording zero lengths is correct — there is
                // no row to restore, and resurrection knows not to invent one.
                var (logicalLength, compressedLength) = lengths.TryGetValue(candidate.Hash, out var l) ? l : (0L, 0);

                newTombstones.Add(new ChunkStoreGcTombstone
                {
                    ChunkStoreId = ctx.ChunkStoreId,
                    Category = bucket.Category,
                    Checksum = candidate.Hash,
                    BucketPrefix = bucket.Prefix,
                    RunId = ctx.RunId,
                    QuarantinedAt = now,
                    EligibleAt = eligibleAt,
                    PackFileNo = candidate.FileNo,
                    PackOffset = candidate.Offset,
                    PackLength = candidate.Length,
                    LogicalLength = logicalLength,
                    CompressedLength = compressedLength
                });

                ctx.Progress.QuarantinedObjects++;
                ctx.Progress.QuarantinedBytes += candidate.Length;
            }

            if (newTombstones.Count == 0)
                continue;

            // Order matters, because these are two separate statements and the process can die
            // between them. Tombstone first: a crash then leaves an object that is both tombstoned
            // and live, which reclaim already refuses to touch and the next run tidies up. The
            // other order would leave an object with neither a catalogue row nor a tombstone —
            // bytes nobody can find and nobody will ever reclaim.
            ctx.Db.ChunkStoreGcTombstones.AddRange(newTombstones);
            await ctx.Db.SaveChangesAsync(ct);
            ctx.Db.ChangeTracker.Clear();

            // Dropping the catalogue row is what actually quarantines the object: it is the row,
            // not the bytes, that the "which of these do you already have?" path consults.
            var toHide = newTombstones.Select(static t => t.Checksum).ToList();

            if (bucket.Category == GcObjectCategory.Chunk)
                await CatalogueRows.ForgetChunksAsync(ctx.Db, ctx.ChunkStoreId, toHide, ct);
            else
                await CatalogueRows.ForgetFileDefinitionsAsync(ctx.Db, ctx.ChunkStoreId, toHide, ct);
        }
    }

    /// <summary>
    /// Deletes the tombstones of <paramref name="hashes"/>. Set-based on a relational database,
    /// row by row elsewhere (the in-memory test provider has no bulk delete).
    /// </summary>
    private static async Task DeleteTombstonesAsync(GcRunContext ctx, GcObjectCategory category, IReadOnlyCollection<Hash32> hashes, CancellationToken ct)
    {
        foreach (var batch in hashes.Chunk(DbBatchSize))
        {
            var list = batch.ToList();
            var query = ctx.Db.ChunkStoreGcTombstones
                .Where(t => t.ChunkStoreId == ctx.ChunkStoreId && t.Category == category && list.Contains(t.Checksum));

            if (ctx.Db.Database.IsRelational())
            {
                await query.ExecuteDeleteAsync(ct);
                continue;
            }

            ctx.Db.ChunkStoreGcTombstones.RemoveRange(await query.ToListAsync(ct));
            await ctx.Db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Deletes release-definition packages that no release row names.
    ///
    /// <para>
    /// These are ordinary files rather than pack entries, and they are orphaned by a different
    /// mechanism than chunks: a release upgrade rewrites a package and removes the original, so
    /// a crash between those steps strands one. The retention window does double duty here — it
    /// keeps a package written moments ago, by an ingest whose release row has not committed
    /// yet, out of reach.
    /// </para>
    /// </summary>
    private async Task SweepReleasePackagesAsync(GcRunContext ctx, HashSet<string> referenced, CancellationToken ct)
    {
        var cutoff = (ctx.StartedAt - ctx.Options.RetentionWindow).UtcDateTime;

        await foreach (var package in ctx.Collector.EnumerateReleasePackagesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();

            // A package a finalize registered is about to be named by a release row; its age is
            // normally protection enough, the registration makes it independent of the clock.
            if (referenced.Contains(package.HashHex) || package.LastWriteUtc > cutoff || ctx.LateRoots.ContainsReleasePackage(package.HashHex))
                continue;

            ctx.Progress.QuarantinedObjects++;
            ctx.Progress.QuarantinedBytes += package.Bytes;

            if (ctx.Options.DryRun)
                continue;

            // Release packages have no deduplication path to hide from, so there is nothing for a
            // quarantine to buy: age plus "no release row names it" is already the full test.
            if (await ctx.Collector.DeleteReleasePackageAsync(package.HashHex, ct))
            {
                ctx.Progress.ReclaimedObjects++;
                ctx.Progress.ReclaimedBytes += package.Bytes;

                // Unlike a pack entry, a release package is its own file: dropping it returns the
                // space immediately, with no compaction or drain in between.
                ctx.Progress.PackBytesDeleted += package.Bytes;
            }
        }
    }

    // =======================================================================
    // Phase 4 — reclaim

    /// <summary>
    /// Physically drops objects whose quarantine has expired, then retires the pack files that
    /// copy-forward compaction superseded.
    ///
    /// <para>
    /// This is the only irreversible step in the whole design, so it is gated twice. The
    /// retention window covers the ordinary case; the ingest barrier covers the one it cannot.
    /// See <see cref="ComputeReclaimBarrierAsync"/>.
    /// </para>
    /// </summary>
    private async Task ReclaimAsync(GcRunContext ctx, GcMarkSet marks, CancellationToken ct)
    {
        var warnings = new List<string>();
        var now = _time.GetUtcNow();
        var barrier = await ComputeReclaimBarrierAsync(ctx, now, ct);
        var budget = CreateCompactionBudget(ctx);
        var dryRun = ctx.Options.DryRun;

        var buckets = await ctx.Db.ChunkStoreGcTombstones
            .Where(t => t.ChunkStoreId == ctx.ChunkStoreId && t.EligibleAt <= now && t.QuarantinedAt < barrier)
            .Select(t => new { t.Category, t.BucketPrefix })
            .Distinct()
            .ToListAsync(ct);

        foreach (var bucketKey in buckets)
        {
            ct.ThrowIfCancellationRequested();

            var bucket = new GcBucketId(bucketKey.Category, bucketKey.BucketPrefix);
            await HookAsync(GcPhasePoint.BeforeReclaimDecision, bucket);

            // Reachable per this run's mark phase. A tombstone on a marked object is the mark of a
            // decision an earlier run got wrong — before F07 was closed, a release committed during
            // a run's mark phase had its objects quarantined — and must be lifted, never acted on.
            var marked = marks.LoadBucket(bucket);

            IGcReclaimReservation reservation;
            List<GcObjectRef> doomed;

            // The decision is made with no ingest step in flight: every store write whose row is
            // still to come has committed (so its row is seen as live below), and every later one
            // finds the condemned entries absent and stores a fresh copy (F09). A finalize that
            // registers after this section finds them absent too and refuses, so the client
            // uploads them again; one that registered before is excluded here.
            await using (await _coordinator.EnterCollectorSectionAsync(ctx.ChunkStoreId, ct))
            {
                var tombstones = await ctx.Db.ChunkStoreGcTombstones
                    .AsNoTracking()
                    .Where(t => t.ChunkStoreId == ctx.ChunkStoreId
                                && t.Category == bucketKey.Category
                                && t.BucketPrefix == bucketKey.BucketPrefix
                                && t.EligibleAt <= now
                                && t.QuarantinedAt < barrier)
                    .ToListAsync(ct);

                if (tombstones.Count == 0)
                    continue;

                // Reachable after all: marked by this run, or named by a release finalized since.
                // Liveness is decided by the release graph, not by the catalogue row, so an object
                // a release needs is kept whether or not it still has a row.
                var reachable = tombstones
                    .Where(t => marked.Contains(t.Checksum) || ctx.LateRoots.Contains(bucketKey.Category, t.Checksum))
                    .ToList();

                // Belt and braces against a resurrection that raced this query: a live catalogue
                // row means something depends on the object, whatever its tombstone says.
                var hashes = tombstones.Select(static t => t.Checksum).ToList();
                var live = await LiveRowsAsync(ctx, bucketKey.Category, hashes, ct);

                var keep = reachable.Select(static t => t.Checksum).ToHashSet();
                keep.UnionWith(live);

                if (keep.Count > 0)
                {
                    ctx.Progress.ResurrectedObjects += keep.Count;

                    if (!dryRun)
                    {
                        if (reachable.Count > 0)
                        {
                            _logger.LogWarning(
                                "GC job {JobId}: {Count} quarantined object(s) in {Bucket} are reachable from a release; their quarantine is lifted instead of reclaiming them",
                                ctx.Job.Id, reachable.Count, bucket);

                            // The row a reachable object lost to quarantine is restored the way a
                            // finalize restores it, so the catalogue and diff downloads see it again.
                            var quarantine = new GcQuarantineService(ctx.Db, NullLogger<GcQuarantineService>.Instance, _coordinator);
                            await quarantine.ResurrectAsync(ctx.ChunkStoreId, bucketKey.Category,
                                reachable.Select(static t => t.Checksum).ToList(), ct);

                            // A finalize resurrecting the same objects does not take the gate, so the
                            // tombstones go with the set-based delete below (no concurrency check) and
                            // the rows with the conflict-tolerant insert.
                            foreach (var entry in ctx.Db.ChangeTracker.Entries<ChunkStoreGcTombstone>().ToList())
                                entry.State = EntityState.Detached;

                            if (bucketKey.Category == GcObjectCategory.Chunk)
                                await CatalogueRows.SaveWithChunkRowsAsync(ctx.Db, [], ct);
                            else
                                await CatalogueRows.SaveWithFileDefinitionRowsAsync(ctx.Db, [], ct);
                            ctx.Db.ChangeTracker.Clear();
                        }

                        // The object is back in use; its tombstone is stale and would otherwise keep
                        // pointing the next run at bytes it must not touch.
                        await DeleteTombstonesAsync(ctx, bucketKey.Category, keep, ct);
                    }
                }

                var candidates = hashes.Where(h => !keep.Contains(h)).ToList();
                if (candidates.Count == 0)
                    continue;

                if (dryRun)
                {
                    // What a real run would condemn. Whether compaction then gets to drop it
                    // (ratio, budget, append pack) is not simulated.
                    var byHash = tombstones.ToDictionary(static t => t.Checksum);
                    ctx.Progress.ReclaimedObjects += candidates.Count;
                    ctx.Progress.ReclaimedBytes += candidates.Sum(h => (long)byHash[h].PackLength);
                    continue;
                }

                reservation = await ctx.Collector.ReserveForReclaimAsync(bucket, candidates, ct);
                doomed = reservation.Doomed.ToList();

                // Tombstones of objects the index no longer resolves (a run that died between
                // compacting and clearing its tombstones): the bytes are already gone, only the
                // database record is left to tidy.
                if (reservation.NotIndexed.Count > 0)
                {
                    try
                    {
                        await DeleteTombstonesAsync(ctx, bucketKey.Category, reservation.NotIndexed, ct);
                    }
                    catch
                    {
                        // Never leave entries condemned (and the handler leased) past a failure.
                        await reservation.DisposeAsync();
                        throw;
                    }

                    ctx.Progress.ReclaimedObjects += reservation.NotIndexed.Count;
                }
            }

            await using (reservation)
            {
                if (doomed.Count == 0)
                    continue;

                await HookAsync(GcPhasePoint.BeforeCompaction, bucket);

                var result = await reservation.ReclaimAsync(ctx.Options, budget, ct);

                foreach (var warning in result.Warnings)
                {
                    _logger.LogWarning("GC job {JobId}: {Warning}", ctx.Job.Id, warning);
                    warnings.Add(warning);
                }

                // Deferral is the difference between "nothing to collect" and "blocked", so it is
                // recorded whether or not the pass also managed to reclaim something.
                ctx.Progress.DeferredObjects += result.DeferredObjects;
                ctx.Progress.PacksSealed += result.PacksSealed;

                if (result.ReclaimedHashes.Count > 0)
                {
                    ctx.Progress.ReclaimedObjects += result.ReclaimedHashes.Count;
                    ctx.Progress.ReclaimedBytes += result.ReclaimedBytes;
                    ctx.Progress.PacksCompacted += result.PacksCompacted + result.PacksRetired;

                    // Only tombstones whose bytes are actually gone are cleared. Objects the
                    // collector deferred — typically because they sit in the pack the bucket is
                    // still appending to — keep theirs and are picked up by a later run. An object
                    // re-uploaded during the compaction got a fresh copy and is not in this list.
                    await DeleteTombstonesAsync(ctx, bucketKey.Category, result.ReclaimedHashes, ct);
                }
            }

            ctx.Db.ChangeTracker.Clear();
            await PersistProgressAsync(ctx, ct);
        }

        if (dryRun)
        {
            _logger.LogInformation(
                "GC job {JobId} [DRY RUN]: would reclaim {Objects} object(s) ({Bytes} B) whose quarantine has expired",
                ctx.Job.Id, ctx.Progress.ReclaimedObjects, ctx.Progress.ReclaimedBytes);
            await PersistProgressAsync(ctx, ct);
            return;
        }

        if (budget.IsExhausted)
        {
            // Not a failure: the run rewrote as much as its allowance permitted and the rest kept
            // its tombstones. Worth saying out loud, because "reclaimed less than there was
            // garbage" otherwise looks like the deferral bug this budget sits next to.
            _logger.LogInformation(
                "GC job {JobId}: compaction budget of {BudgetBytes} bytes spent; the remaining garbage keeps its tombstones for the next run",
                ctx.Job.Id, budget.TotalBytes);
        }

        // Superseded pack files become deletable once no reader can still be holding an address
        // into them. This also cleans up after any run that died mid-compaction.
        var purge = await ctx.Collector.PurgeObsoletePacksAsync(ctx.Options.ObsoletePackDrainWindow, ct);
        ctx.Progress.PacksDeleted += purge.PacksDeleted;
        ctx.Progress.PackBytesDeleted += purge.BytesFreed;

        // A degraded bucket's index is known to be incomplete, so the handler refused to purge it.
        // Say so on the run: the space it holds stays occupied until an index rebuild clears it.
        foreach (var bucket in purge.RefusedBuckets)
        {
            var warning = $"{bucket}: pack purge refused because the bucket is degraded (index incomplete); run a chunk-store rebuild";
            _logger.LogError("GC job {JobId}: {Warning}", ctx.Job.Id, warning);
            warnings.Add(warning);
        }

        // A completed run that could not rewrite some packs is still a success — but silently
        // succeeding while freeing nothing is exactly how a broken store stays broken.
        if (warnings.Count > 0)
        {
            ctx.Job.ErrorDetails = JsonSerializer.Serialize(
                warnings.Distinct(StringComparer.Ordinal).Take(MaxReportedWarnings)
                    .Select(static w => new { Warning = w }).ToArray());
        }

        await PersistProgressAsync(ctx, ct);
    }

    private static async Task<HashSet<Hash32>> LiveRowsAsync(GcRunContext ctx, GcObjectCategory category, List<Hash32> hashes, CancellationToken ct)
    {
        var live = new HashSet<Hash32>();
        foreach (var batch in hashes.Chunk(DbBatchSize))
        {
            var list = batch.ToList();
            var found = category == GcObjectCategory.Chunk
                ? await ctx.Db.Chunks
                    .Where(c => c.ChunkStoreId == ctx.ChunkStoreId && list.Contains(c.Checksum))
                    .Select(c => c.Checksum)
                    .ToListAsync(ct)
                : await ctx.Db.FileDefinitions
                    .Where(f => f.ChunkStoreId == ctx.ChunkStoreId && list.Contains(f.Checksum))
                    .Select(f => f.Checksum)
                    .ToListAsync(ct);
            live.UnionWith(found);
        }

        return live;
    }

    /// <summary>
    /// How much rewriting this run may do, being the smaller of the configured ceiling and what
    /// the store volume can spare.
    /// </summary>
    /// <remarks>
    /// Compaction needs the space before it returns any, so the volume has to hold a pack and its
    /// rewritten copy at once. Sizing the run against free space is what stops a large backlog
    /// from trying to reclaim itself into a full disk.
    /// </remarks>
    private GcCompactionBudget CreateCompactionBudget(GcRunContext ctx)
    {
        var options = ctx.Options;
        var ceiling = options.MaxBytesToCompactPerRun > 0 ? options.MaxBytesToCompactPerRun : long.MaxValue;

        var (totalBytes, freeBytes) = ctx.Collector.GetVolumeSpace();

        if (totalBytes > 0 && options.CompactionFreeSpaceReserveFraction > 0)
        {
            var reserve = (long)(totalBytes * options.CompactionFreeSpaceReserveFraction);
            ceiling = Math.Min(ceiling, Math.Max(0, freeBytes - reserve));
        }

        _logger.LogInformation(
            "GC job {JobId}: compaction budget {BudgetBytes} bytes (volume {FreeBytes} free of {TotalBytes})",
            ctx.Job.Id, ceiling, freeBytes, totalBytes);

        return new GcCompactionBudget(ceiling, options.MaxPacksToCompactPerRun);
    }

    /// <summary>
    /// The instant before which a quarantine must have started for its objects to be safe to
    /// destroy.
    ///
    /// <para>
    /// An ingest that was told "you already have this object" will not upload it, and relies on
    /// finalize-time resurrection to repair the reference. That only works while the bytes are
    /// still there. So for any ingest session still running, nothing quarantined <em>after</em>
    /// that session began may be destroyed — the session could have asked about it before the
    /// quarantine hid it.
    /// </para>
    /// <para>
    /// In the normal case every session is far younger than the retention window and the barrier
    /// is inert. It earns its place on the pathological one: a session that has been streaming
    /// for longer than the retention window, where the window alone would let the collector
    /// delete data the session still believes it has.
    /// </para>
    /// </summary>
    private static async Task<DateTimeOffset> ComputeReclaimBarrierAsync(GcRunContext ctx, DateTimeOffset now, CancellationToken ct)
    {
        var oldestActiveSession = await ctx.Db.IngestSessions
            .Where(s => s.Repository.ChunkStoreId == ctx.ChunkStoreId
                        && (s.State == IngestSessionState.Created || s.State == IngestSessionState.InProgress)
                        && s.ExpiresAt > now)
            .OrderBy(s => s.StartedAt)
            .Select(s => (DateTimeOffset?)s.StartedAt)
            .FirstOrDefaultAsync(ct);

        return oldestActiveSession is { } started && started < now ? started : now;
    }

    // =======================================================================
    // Progress plumbing

    private async Task PersistProgressAsync(GcRunContext ctx, CancellationToken ct)
    {
        // The job row is the cancellation channel as well as the progress channel: an operator
        // cancelling through the API writes the status, and the run notices it here.
        var freshStatus = await ctx.Db.BackgroundJobs
            .Where(j => j.Id == ctx.Job.Id)
            .Select(j => j.Status)
            .FirstOrDefaultAsync(CancellationToken.None);

        if (freshStatus == BackgroundJobStatus.Cancelled)
            throw new OperationCanceledException($"GC job {ctx.Job.Id} was cancelled by an operator.");

        ctx.Job.ProgressData = JsonSerializer.Serialize(ctx.Progress);

        // Re-attached explicitly, because the sweep and reclaim phases call ChangeTracker.Clear()
        // to stop the tracker growing with hundreds of thousands of tombstones — and that detaches
        // this job row along with them. Without this the write silently succeeds and persists
        // nothing, which is invisible here: the broadcast below still goes out, so progress keeps
        // moving on screen while the database row stops changing.
        ctx.Db.BackgroundJobs.Update(ctx.Job);
        await ctx.Db.SaveChangesAsync(CancellationToken.None);
        await BroadcastAsync(ctx.Job, ctx.JobData, ctx.Progress, ct);
    }

    private async Task FailAsync(
        BinStashDbContext db,
        BackgroundJob job,
        ChunkStoreGcJobData? jobData,
        ChunkStoreGcProgressData progress,
        string error,
        CancellationToken ct)
    {
        job.Status = BackgroundJobStatus.Failed;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ProgressData = JsonSerializer.Serialize(progress);
        job.ErrorDetails = JsonSerializer.Serialize(new[] { new { Error = error } });

        db.ChangeTracker.Clear();
        db.BackgroundJobs.Update(job);
        await db.SaveChangesAsync(ct);
        await BroadcastAsync(job, jobData, progress, ct);
    }

    private async Task BroadcastAsync(
        BackgroundJob job, ChunkStoreGcJobData? jobData, ChunkStoreGcProgressData progress, CancellationToken ct)
    {
        try
        {
            var dto = new BackgroundJobProgressDto
            {
                JobId = job.Id,
                JobType = job.JobType,
                Status = job.Status.ToString(),
                TotalBuckets = progress.TotalBuckets,
                ProcessedBuckets = progress.ProcessedBuckets,
                FailedBuckets = 0,
                TotalReleases = progress.TotalReleases,
                GcPhase = progress.Phase,
                MarkedReleases = progress.MarkedReleases,
                ResolvedFileDefinitions = progress.ResolvedFileDefinitions,
                ProcessedFileDefinitionGroups = progress.ProcessedFileDefinitionGroups,
                TotalFileDefinitionGroups = progress.TotalFileDefinitionGroups,
                ReachableObjects = progress.ReachableObjects,
                QuarantinedObjects = progress.QuarantinedObjects,
                QuarantinedBytes = progress.QuarantinedBytes,
                ReclaimedObjects = progress.ReclaimedObjects,
                ReclaimedBytes = progress.ReclaimedBytes,
                DeferredObjects = progress.DeferredObjects,
                PacksSealed = progress.PacksSealed,
                PacksCompacted = progress.PacksCompacted,
                PacksDeleted = progress.PacksDeleted,
                PackBytesDeleted = progress.PackBytesDeleted,
                ResurrectedObjects = progress.ResurrectedObjects,
                GcDryRun = jobData?.DryRun ?? false,
                ChunkStoreId = jobData?.ChunkStoreId,
                StartedAt = job.StartedAt,
                CompletedAt = job.CompletedAt
            };

            await _eventSender.SendAsync($"BackgroundJobProgress_{job.Id}", dto, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to broadcast progress for GC job {JobId}", job.Id);
        }
    }
}

/// <summary>Points in a run at which <see cref="ChunkStoreGcService.PhaseHook"/> is awaited.</summary>
internal enum GcPhasePoint
{
    AfterReleaseListRead,
    AfterSweep,
    BeforeReclaimDecision,
    BeforeCompaction
}
