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
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Server.Configuration;
using BinStash.Server.GraphQL;
using BinStash.Server.Services.Ingest;
using BinStash.Server.Services.Reachability;
using BinStash.Server.Services.ReleaseUpgrade;
using HotChocolate.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Services.ChunkStores;

/// <summary>
/// Executes a <c>ChunkStoreVerify</c> job: an integrity check of one chunk store.
///
/// <list type="number">
///   <item><b>Packs.</b> Every pack entry of every bucket is read, checksum-verified, decompressed
///   and re-hashed (BLAKE3 for chunks), and every index entry is checked to point at a valid entry
///   with that key (<see cref="IChunkStoreStorage.VerifyAsync"/>).</item>
///   <item><b>Releases.</b> Every release variant on the store is walked to its file definitions
///   and chunks — the same walk the GC mark phase does — and a variant is reported as affected
///   when its definition is unreadable, or any object it needs is bad or not in the index at all.
///   Because of deduplication one bad chunk can break many releases; this is the only place that
///   mapping exists (the database has no chunk → release index).</item>
///   <item><b>Catalogue.</b> Every bad object is read once more, and the catalogue row of each one
///   that read proves missing or damaged is removed (<see cref="CatalogueRows"/>), exactly as a
///   failed download does. The row is what tells a publishing client the object is already stored;
///   without it, the next publish of the same content uploads the object again and the store
///   appends a fresh copy and repoints its index. Without this step, damage only the verify job
///   can see (inside an entry, under a live index entry) was invisible to the index-only checks a
///   publish runs, so a republish uploaded nothing and the release stayed broken (B4).</item>
/// </list>
///
/// <para>
/// The pack store itself is never modified: the job repairs nothing on disk. A row is removed only
/// on definitive damage (<see cref="StoredContentCheck.IsDamage"/>) — never on an I/O error, a
/// sharing violation or an incomplete index, and never for an object the confirming read finds
/// intact. Damage no index entry references (the copy a repair superseded, crash garbage) costs no
/// row.
/// </para>
/// <para>
/// Findings, removed rows, affected releases and what to do are recorded in the job's
/// <see cref="BackgroundJob.ErrorDetails"/> and logged. The job ends <c>Failed</c> when an object or
/// a release is affected, or a bucket could not be checked; unreferenced damaged ranges alone are
/// warnings on a <c>Completed</c> job.
/// </para>
/// <para>
/// Removing rows is safe for garbage collection (which this job excludes through
/// <see cref="ChunkStoreJobGate"/>): GC marks from the release walk and sweeps from what the store
/// enumerates, so a row-less object a release references is still marked and kept. Rows only feed
/// a tombstone's recorded lengths and reclaim's last-moment "still in use" check, neither of which
/// a referenced object reaches.
/// </para>
/// </summary>
public sealed class ChunkStoreVerifyService
{
    private const int PersistEvery = 64;
    private const int MaxRecordedFindings = 500;
    private const int MaxRecordedKeptRows = 50;

    private readonly BinStashDbContext _db;
    private readonly IChunkStoreStorageFactory _storageFactory;
    private readonly ITopicEventSender _eventSender;
    private readonly ILogger<ChunkStoreVerifyService> _logger;
    private readonly ChunkStoreVerifySettings _settings;

    public ChunkStoreVerifyService(
        BinStashDbContext db, IChunkStoreStorageFactory storageFactory, ITopicEventSender eventSender,
        IOptions<ChunkStoreVerifySettings> settings, ILogger<ChunkStoreVerifyService> logger)
    {
        _db = db;
        _storageFactory = storageFactory;
        _eventSender = eventSender;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task ExecuteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await _db.BackgroundJobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null || job.Status is BackgroundJobStatus.Cancelled)
            return;

        var jobData = JsonSerializer.Deserialize<ChunkStoreVerifyJobData>(job.JobData ?? "{}");
        var store = jobData is null ? null : await _db.ChunkStores.FindAsync([jobData.ChunkStoreId], cancellationToken);
        if (store is null)
        {
            await FinishAsync(job, jobData, new ChunkStoreVerifyProgressData(), BackgroundJobStatus.Failed,
                [new { Error = "Chunk store not found or job data invalid." }]);
            return;
        }

        var progress = new ChunkStoreVerifyProgressData { TotalBuckets = 4096 * 2, Phase = "Packs" };
        job.Status = BackgroundJobStatus.Running;
        job.StartedAt = DateTimeOffset.UtcNow;
        job.ProgressData = JsonSerializer.Serialize(progress);
        await _db.SaveChangesAsync(cancellationToken);
        await BroadcastAsync(job, jobData, progress);

        var findings = new List<StoreVerifyFinding>();
        var affected = new List<string>();

        try
        {
            var storage = _storageFactory.Create(store);

            // Phase 1 — every pack entry.
            var reporter = new SyncProgress<StoreVerifyBucketReport>(report =>
            {
                progress.ProcessedBuckets++;
                progress.EntriesVerified += report.EntriesVerified;
                progress.BytesVerified += report.BytesVerified;

                if (report.Findings.Count > 0)
                {
                    progress.BucketsWithFindings++;
                    findings.AddRange(report.Findings);
                    progress.Findings = findings.Count;
                    progress.BadObjects = findings.Count(static f => f.AffectsObject);

                    foreach (var finding in report.Findings)
                        _logger.LogError("Verify job {JobId}: {Finding}", jobId, finding);
                }

                if (progress.ProcessedBuckets % PersistEvery == 0)
                    PersistAsync(job, jobData, progress).GetAwaiter().GetResult();
            });

            await storage.VerifyAsync(reporter, cancellationToken);

            // Phase 2 — map to releases.
            progress.Phase = "Releases";
            await PersistAsync(job, jobData, progress);
            var releasesWalked = await MapAffectedReleasesAsync(storage, store.Id, findings, affected, progress, job, jobData, cancellationToken);

            // Phase 3 — forget what the store cannot serve, so the next publish re-uploads it.
            progress.Phase = "Catalogue";
            await PersistAsync(job, jobData, progress);
            var cleanup = await ForgetUnservableObjectsAsync(storage, store, findings, progress, jobId, cancellationToken);

            progress.Phase = "Completed";
            var failed = IsFailure(findings, affected.Count, releasesWalked) || cleanup.Error is not null;
            var details = BuildDetails(findings, affected, cleanup, failed, releasesWalked);
            await FinishAsync(job, jobData, progress, failed ? BackgroundJobStatus.Failed : BackgroundJobStatus.Completed, details);

            _logger.Log(failed ? LogLevel.Error : LogLevel.Information,
                "Verify job {JobId} {Result}: {Entries} entries / {Bytes} bytes in {Buckets} buckets verified; {Findings} finding(s), {BadObjects} bad object(s), {Missing} referenced chunk(s) missing, {Affected} of {Releases} release variant(s) affected, {RowsRemoved} catalogue row(s) removed",
                jobId, failed ? "FAILED" : "passed", progress.EntriesVerified, progress.BytesVerified, progress.ProcessedBuckets,
                progress.Findings, progress.BadObjects, progress.MissingChunks, progress.AffectedReleases, progress.TotalReleases, progress.CatalogueRowsRemoved);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FinishAsync(job, jobData, progress, BackgroundJobStatus.Cancelled, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Verify job {JobId} failed", jobId);
            await FinishAsync(job, jobData, progress, BackgroundJobStatus.Failed, [new { Error = ex.ToString() }]);
        }
    }

    /// <summary>
    /// Walks every release variant on the store and records the ones that need a bad, missing or
    /// unreadable object. Each chunk is looked up in the index once, however many releases share it.
    /// </summary>
    /// <returns>Whether the releases were walked (the backend offers the walk's collector).</returns>
    private async Task<bool> MapAffectedReleasesAsync(
        IChunkStoreStorage storage, Guid chunkStoreId, List<StoreVerifyFinding> findings, List<string> affected,
        ChunkStoreVerifyProgressData progress, BackgroundJob job, ChunkStoreVerifyJobData? jobData, CancellationToken ct)
    {
        if (storage.GarbageCollector is not { } collector)
            return false;

        var badChunks = BadObjects(findings, "chunks/");
        var badFileDefs = BadObjects(findings, "fileDefs/");
        var checkedChunks = new Dictionary<Hash32, bool>(); // hash → present and healthy

        var roots = await ReleaseRootQueries.ForChunkStore(_db, chunkStoreId).ToListAsync(ct);
        progress.TotalReleases = roots.Count;
        var walker = new ReleaseReachabilityWalker(storage, collector);

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            var reason = await FirstProblemAsync(root);
            if (reason is not null)
            {
                // The operator has to republish it, so name the repository too (the root alone
                // carries only the version, target and variant id).
                var repository = await _db.ReleaseVariants.AsNoTracking()
                    .Where(v => v.Id == root.Id)
                    .Select(v => v.Release.Repository.Name)
                    .FirstOrDefaultAsync(ct);
                var release = $"{root.Describe()} in repository '{repository ?? "?"}'";
                affected.Add($"{release}: {reason}");
                progress.AffectedReleases = affected.Count;
                _logger.LogError("Verify job {JobId}: release {Release} is affected: {Reason}", job.Id, release, reason);
            }

            progress.CheckedReleases++;
            if (progress.CheckedReleases % PersistEvery == 0)
                await PersistAsync(job, jobData, progress);
        }

        return true;

        async Task<string?> FirstProblemAsync(ReleaseRoot root)
        {
            IReadOnlyList<Hash32> files;
            try
            {
                files = await walker.ReadReferencedFileHashesAsync(root, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"release definition unreadable ({ex.Message})";
            }

            foreach (var file in files)
            {
                if (badFileDefs.Contains(file))
                    return $"file definition {file.ToHexString()} is damaged";

                IReadOnlyList<Hash32> chunks;
                try
                {
                    chunks = await walker.ReadChunkHashesAsync(file, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return $"file definition {file.ToHexString()} unreadable ({ex.Message})";
                }

                foreach (var chunk in chunks)
                {
                    if (!checkedChunks.TryGetValue(chunk, out var ok))
                    {
                        ok = !badChunks.Contains(chunk) && await storage.ContainsChunkAsync(chunk.ToHexString());
                        if (!ok && !badChunks.Contains(chunk))
                        {
                            progress.MissingChunks++;
                            findings.Add(new StoreVerifyFinding($"chunks/{chunk.ToHexString()[..3]}", StoreVerifyFindingKinds.MissingObject,
                                chunk.ToHexString(), null, "referenced by a release but not in the index"));
                        }

                        checkedChunks[chunk] = ok;
                    }

                    if (!ok)
                        return $"file {file.ToHexString()} needs chunk {chunk.ToHexString()}, which is {(badChunks.Contains(chunk) ? "damaged" : "missing")}";
                }
            }

            return null;
        }
    }

    /// <summary>What the catalogue phase did.</summary>
    /// <param name="ChunkRowsRemoved">Chunk rows actually deleted.</param>
    /// <param name="FileDefinitionRowsRemoved">File-definition rows actually deleted.</param>
    /// <param name="Confirmed">Bad objects a fresh read proved missing or damaged.</param>
    /// <param name="Kept">Bad objects whose row was left alone, each with the reason.</param>
    /// <param name="Error">Why no rows (or not all) were removed, when that is a failure: the database refused, or the run hit its removal limit.</param>
    /// <param name="Unavailable">Bad objects kept because the storage around them is missing or empty.</param>
    /// <param name="FirstUnavailableReason">What was missing, for the first of those.</param>
    internal sealed record CatalogueCleanup(
        int ChunkRowsRemoved, int FileDefinitionRowsRemoved, int Confirmed, IReadOnlyList<string> Kept, string? Error,
        int Unavailable = 0, string? FirstUnavailableReason = null)
    {
        public int RowsRemoved => ChunkRowsRemoved + FileDefinitionRowsRemoved;
    }

    /// <summary>
    /// Removes the catalogue rows of the bad objects a fresh read proves missing or damaged, so the
    /// next publish of content that contains them is asked to upload them again — which repairs the
    /// store. The same rule as a failed download (<c>ReleaseEndpoints.ForgetDamagedObjectAsync</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scan's verdict is not taken on trust. Every candidate is read once more through the
    /// normal read path, and only a read failing with definitive damage
    /// (<see cref="StoredContentCheck.IsDamage"/>) costs a row:
    /// </para>
    /// <list type="bullet">
    ///   <item>A read that succeeds means the object was repaired since the scan (a concurrent
    ///   upload), or the scan was wrong; the row stays.</item>
    ///   <item>An I/O error, a sharing violation or an <see cref="IncompleteIndexException"/> says
    ///   nothing about the data; the row stays.</item>
    ///   <item>"Not in the index" in a bucket whose index is known to be incomplete (degraded, or
    ///   unreadable during the scan) is not evidence either; the row stays until a rebuild.</item>
    ///   <item>Damage is only believed while the storage around the object is there
    ///   (<see cref="IChunkStoreStorage.WhyBucketUnavailable"/>, checked after the read): a missing
    ///   store root, category or bucket directory, or an emptied bucket directory, is storage that
    ///   went away — an unmounted volume, a wrong path — not lost data, and the row stays. A pack
    ///   missing next to its siblings is an individual loss and does cost the row.</item>
    /// </list>
    /// <para>
    /// Finally, a run that would remove more rows than <see cref="ChunkStoreVerifySettings"/> allows
    /// removes none: that much damage at once is far more likely to be a storage problem the checks
    /// above did not catch than real rot, and the operator is asked to check the storage first.
    /// </para>
    /// <para>
    /// Removing rows never fails the job's findings: a database error here is reported next to them.
    /// </para>
    /// </remarks>
    private async Task<CatalogueCleanup> ForgetUnservableObjectsAsync(
        IChunkStoreStorage storage, ChunkStore store, IReadOnlyList<StoreVerifyFinding> findings,
        ChunkStoreVerifyProgressData progress, Guid jobId, CancellationToken ct)
    {
        var incompleteBuckets = findings
            .Where(static f => f.Kind is StoreVerifyFindingKinds.DegradedBucket or StoreVerifyFindingKinds.UnreadableBucket)
            .Select(static f => f.Bucket)
            .ToHashSet(StringComparer.Ordinal);

        var candidates = findings
            .Where(static f => f.AffectsObject && f.ObjectHash is not null)
            .Select(static f => (f.Bucket, Hex: f.ObjectHash!))
            .Distinct()
            .ToList();

        var chunks = new List<Hash32>();
        var fileDefinitions = new List<Hash32>();
        var kept = new List<string>();
        var unavailable = 0;
        string? firstUnavailable = null;

        foreach (var (bucket, hex) in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var isChunk = bucket.StartsWith("chunks/", StringComparison.Ordinal);
            if (!isChunk && !bucket.StartsWith("fileDefs/", StringComparison.Ordinal))
                continue;

            var reason = await WhyKeepRowAsync(storage, isChunk, hex, incompleteBuckets.Contains(bucket));

            // After the read, so a directory that vanished while it ran is seen.
            if (reason is null && storage.WhyBucketUnavailable(bucket) is { } missing)
            {
                unavailable++;
                firstUnavailable ??= missing;
                reason = $"its storage is not available ({missing}), so the failed read proves nothing; check the storage, then verify again";
            }

            if (reason is null)
            {
                (isChunk ? chunks : fileDefinitions).Add(Hash32.FromHexString(hex));
            }
            else
            {
                kept.Add($"{(isChunk ? "chunk" : "file definition")} {hex}: {reason}");
                _logger.LogWarning("Verify job {JobId}: catalogue row of {Bucket} object {Hash} kept: {Reason}", jobId, bucket, hex, reason);
            }
        }

        var confirmed = chunks.Count + fileDefinitions.Count;
        if (unavailable > 0)
        {
            _logger.LogError(
                "Verify job {JobId}: chunk store {ChunkStoreName} ({ChunkStoreId}) is not fully available ({Reason}); {Count} object(s) kept their catalogue rows. " +
                "Check the storage (volume mounted, store path correct), then run verify again",
                jobId, store.Name, store.Id, firstUnavailable, unavailable);
        }

        if (RemovalLimitExceeded(confirmed, progress.EntriesVerified) is { } limit)
        {
            var refusal =
                $"Refusing to remove {confirmed} catalogue row(s) in one run (limit: {limit}). This many damaged objects at once usually means " +
                "the storage is not what it should be — an unmounted or swapped volume, a wrong store path, a restore that is incomplete — " +
                "rather than that the data rotted. Nothing was removed. Check the storage and run verify again. If the damage is real, " +
                $"raise {ChunkStoreVerifySettings.SectionName}:{nameof(ChunkStoreVerifySettings.MaxCatalogueRowsRemovedPerRun)} " +
                $"(and {nameof(ChunkStoreVerifySettings.MaxCatalogueRowsRemovedFraction)}) for one run, or republish the affected releases " +
                "after a download of each has removed the rows of what it fails on.";
            _logger.LogError("Verify job {JobId}: chunk store {ChunkStoreName} ({ChunkStoreId}): {Refusal}", jobId, store.Name, store.Id, refusal);
            return new CatalogueCleanup(0, 0, confirmed, kept, refusal, unavailable, firstUnavailable);
        }

        int chunkRows = 0, fileDefinitionRows = 0;
        string? error = null;
        try
        {
            // The count is recorded after each call, so a cancel in between does not hide it.
            if (chunks.Count > 0)
                progress.CatalogueRowsRemoved = chunkRows = await CatalogueRows.ForgetChunksAsync(_db, store.Id, chunks, ct);
            if (fileDefinitions.Count > 0)
                fileDefinitionRows = await CatalogueRows.ForgetFileDefinitionsAsync(_db, store.Id, fileDefinitions, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"Removing the catalogue rows of {confirmed} damaged object(s) failed " +
                    $"({ex.GetType().Name}: {ex.Message}); a publish will skip them until a download of an affected release " +
                    "removes them, or this job runs again.";
            _logger.LogError(ex, "Verify job {JobId}: could not remove the catalogue rows of damaged objects in chunk store {ChunkStoreName} ({ChunkStoreId})",
                jobId, store.Name, store.Id);
        }

        progress.CatalogueRowsRemoved = chunkRows + fileDefinitionRows;

        if (confirmed > 0)
        {
            _logger.LogError(
                "INTEGRITY FAILURE in chunk store {ChunkStoreName} ({ChunkStoreId}): verify job {JobId} confirmed {Count} object(s) the store cannot serve " +
                "and removed {ChunkRows} chunk and {FileDefinitionRows} file-definition catalogue row(s); the next publish of content that contains them " +
                "uploads them again and repairs the store: {Objects}",
                store.Name, store.Id, jobId, confirmed, chunkRows, fileDefinitionRows,
                Describe(chunks.Select(static h => "chunk " + h.ToHexString()).Concat(fileDefinitions.Select(static h => "file definition " + h.ToHexString()))));
        }

        return new CatalogueCleanup(chunkRows, fileDefinitionRows, confirmed, kept, error, unavailable, firstUnavailable);
    }

    /// <summary>
    /// The limit <paramref name="rows"/> removals would exceed, described for the operator, or
    /// <see langword="null"/> when they are within <see cref="ChunkStoreVerifySettings"/>.
    /// </summary>
    internal string? RemovalLimitExceeded(int rows, long entriesVerified)
    {
        if (rows == 0)
            return null;

        var max = Math.Max(0, _settings.MaxCatalogueRowsRemovedPerRun);
        if (rows > max)
            return max == 0 ? "0, row removal is disabled" : $"{max} per run";

        var fraction = _settings.MaxCatalogueRowsRemovedFraction;
        if (rows > _settings.FractionLimitAppliesAbove && fraction >= 0 && rows > fraction * entriesVerified)
            return FormattableString.Invariant($"{fraction * 100:0.##} % of the {entriesVerified} verified entries");

        return null;
    }
    /// <summary>
    /// Reads a bad object once more. <see langword="null"/> when the read proves it missing or
    /// damaged; otherwise why its catalogue row must stay.
    /// </summary>
    private static async Task<string?> WhyKeepRowAsync(IChunkStoreStorage storage, bool isChunk, string hex, bool bucketIndexIncomplete)
    {
        try
        {
            var data = isChunk
                ? await storage.RetrieveChunkAsync(hex)
                : await storage.RetrieveFileDefinitionAsync(hex);

            return data is null ? null : "it reads back intact now (repaired since the scan?); verify again";
        }
        catch (System.Collections.Generic.KeyNotFoundException) when (bucketIndexIncomplete)
        {
            return "it is not in the index, but the bucket's index is incomplete, so that proves nothing; run a rebuild, then verify again";
        }
        catch (Exception ex) when (ex is not OperationCanceledException && StoredContentCheck.IsDamage(ex))
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"the confirming read failed without proving damage ({ex.GetType().Name}: {ex.Message}); verify again";
        }
    }

    /// <summary>Finding kinds that hold no object any index entry or release needs.</summary>
    private static bool IsWarning(StoreVerifyFinding finding)
        => finding.Kind is StoreVerifyFindingKinds.PendingTailRepair or StoreVerifyFindingKinds.DamagedRange;

    /// <summary>
    /// Whether the findings make the job <c>Failed</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A torn tail already scheduled to be cut at the bucket's next write holds no object; after a
    /// crash every cold bucket would otherwise fail the verify until it is written to.
    /// </para>
    /// <para>
    /// A damaged range no index entry references is, after a repair, the superseded copy — and
    /// otherwise crash garbage or a lost object. A lost object a release needs is not in the index,
    /// so the release walk reports it as missing and that release as affected, which fails the job.
    /// With every release walked and none affected, the range holds nothing anyone needs: a warning,
    /// not a failure. Without the walk (a backend with no collector) that cannot be shown, so it
    /// stays a failure.
    /// </para>
    /// </remarks>
    internal static bool IsFailure(IReadOnlyCollection<StoreVerifyFinding> findings, int affectedReleases, bool releasesWalked)
        => affectedReleases > 0
           || findings.Any(f => f.Kind == StoreVerifyFindingKinds.DamagedRange ? !releasesWalked : !IsWarning(f));

    private static List<object> BuildDetails(
        IReadOnlyList<StoreVerifyFinding> findings, IReadOnlyList<string> affected, CatalogueCleanup cleanup, bool failed, bool releasesWalked)
    {
        var details = new List<object>();

        // What to do comes first, ahead of the (capped) finding list.
        if (cleanup.RowsRemoved > 0)
        {
            details.Add(new
            {
                Error = $"{cleanup.RowsRemoved} catalogue row(s) removed ({cleanup.ChunkRowsRemoved} chunk(s), {cleanup.FileDefinitionRowsRemoved} file definition(s)) " +
                        "of objects the store cannot serve. To repair: republish each affected release listed below with the same content " +
                        "(any new version number; only the damaged objects are uploaded again), then run verify again. Until then the affected " +
                        "releases cannot be downloaded or installed. An object no release references needs no action."
            });
        }
        else if (cleanup.Confirmed > 0 && cleanup.Error is null)
        {
            details.Add(new
            {
                Error = $"{cleanup.Confirmed} damaged object(s) had no catalogue row left to remove (removed earlier by a failed download or publish, " +
                        "or quarantined by GC), so the next publish already uploads them again. To repair: republish each affected release " +
                        "listed below with the same content, then run verify again."
            });
        }

        if (cleanup.Error is not null)
            details.Add(new { Error = cleanup.Error });

        if (cleanup.Unavailable > 0)
        {
            details.Add(new
            {
                Error = $"{cleanup.Unavailable} damaged-looking object(s) kept their catalogue rows because the storage around them is not available " +
                        $"({cleanup.FirstUnavailableReason}). Check the storage (volume mounted, store path correct), then run verify again."
            });
        }

        foreach (var reason in cleanup.Kept.Take(MaxRecordedKeptRows))
            details.Add(new { Error = $"catalogue row kept for {reason}" });
        if (cleanup.Kept.Count > MaxRecordedKeptRows)
            details.Add(new { Error = $"… and {cleanup.Kept.Count - MaxRecordedKeptRows} more kept row(s); see the server log" });

        if (affected.Count > 0 && cleanup.Confirmed == 0)
        {
            details.Add(new
            {
                Error = $"{affected.Count} release variant(s) are affected. Republish them with the same content to repair the store " +
                        "(a download or a publish removes the catalogue row of an object it finds missing or damaged, and the next publish " +
                        "uploads it again), then run verify again."
            });
        }

        details.AddRange(affected.Select(static a => (object)new { Error = $"affected release {a}" }));

        var unreferenced = findings.Count(static f => f.Kind == StoreVerifyFindingKinds.DamagedRange);
        if (unreferenced > 0 && releasesWalked)
        {
            details.Add(new
            {
                Warning = $"{unreferenced} damaged range(s) not referenced by the index: the copies a repair superseded, or crash garbage. " +
                          (failed ? "Unless a release above is affected by a lost object, nothing depends on them." : "No object or release depends on them, and no action is needed.")
            });
        }

        // A damaged range is only shown to be harmless by the release walk (see IsFailure).
        details.AddRange(findings.Take(MaxRecordedFindings).Select(f => IsWarning(f) && (releasesWalked || f.Kind != StoreVerifyFindingKinds.DamagedRange)
            ? (object)new { Warning = f.ToString() }
            : new { Error = f.ToString() }));

        if (findings.Count > MaxRecordedFindings)
            details.Add(new { Error = $"… and {findings.Count - MaxRecordedFindings} more finding(s); see the server log" });

        return details;
    }

    private static string Describe(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 20
            ? string.Join(", ", list)
            : string.Join(", ", list.Take(20)) + $", … ({list.Count - 20} more)";
    }

    private static HashSet<Hash32> BadObjects(IEnumerable<StoreVerifyFinding> findings, string bucketPrefix)
        => findings
            .Where(f => f.AffectsObject && f.ObjectHash is not null && f.Bucket.StartsWith(bucketPrefix, StringComparison.Ordinal))
            .Select(static f => Hash32.FromHexString(f.ObjectHash!))
            .ToHashSet();

    private async Task PersistAsync(BackgroundJob job, ChunkStoreVerifyJobData? jobData, ChunkStoreVerifyProgressData progress)
    {
        job.ProgressData = JsonSerializer.Serialize(progress);
        await _db.SaveChangesAsync(CancellationToken.None);
        await BroadcastAsync(job, jobData, progress);
    }

    private async Task FinishAsync(BackgroundJob job, ChunkStoreVerifyJobData? jobData, ChunkStoreVerifyProgressData progress, BackgroundJobStatus status, IReadOnlyCollection<object>? details)
    {
        job.Status = status;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ProgressData = JsonSerializer.Serialize(progress);
        if (details is { Count: > 0 })
            job.ErrorDetails = JsonSerializer.Serialize(details);

        await _db.SaveChangesAsync(CancellationToken.None);
        await BroadcastAsync(job, jobData, progress);
    }

    private async Task BroadcastAsync(BackgroundJob job, ChunkStoreVerifyJobData? jobData, ChunkStoreVerifyProgressData progress)
    {
        try
        {
            await _eventSender.SendAsync($"BackgroundJobProgress_{job.Id}", new BackgroundJobProgressDto
            {
                JobId = job.Id,
                JobType = job.JobType,
                Status = job.Status.ToString(),
                TotalBuckets = progress.TotalBuckets,
                ProcessedBuckets = progress.ProcessedBuckets,
                FailedBuckets = progress.BucketsWithFindings,
                ChunkStoreId = jobData?.ChunkStoreId,
                StartedAt = job.StartedAt,
                CompletedAt = job.CompletedAt
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to broadcast progress for verify job {JobId}", job.Id);
        }
    }

    /// <summary>An <see cref="IProgress{T}"/> that runs its callback inline, in report order.</summary>
    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

/// <summary>Maps persisted verify progress to its GraphQL shape.</summary>
public static class VerifyProgressMapper
{
    public static VerifyJobProgressGql ToGql(ChunkStoreVerifyProgressData? progress) => new()
    {
        Phase = progress?.Phase ?? "Pending",
        TotalBuckets = progress?.TotalBuckets ?? 0,
        ProcessedBuckets = progress?.ProcessedBuckets ?? 0,
        BucketsWithFindings = progress?.BucketsWithFindings ?? 0,
        EntriesVerified = progress?.EntriesVerified ?? 0,
        BytesVerified = progress?.BytesVerified ?? 0,
        Findings = progress?.Findings ?? 0,
        BadObjects = progress?.BadObjects ?? 0,
        TotalReleases = progress?.TotalReleases ?? 0,
        CheckedReleases = progress?.CheckedReleases ?? 0,
        AffectedReleases = progress?.AffectedReleases ?? 0,
        MissingChunks = progress?.MissingChunks ?? 0,
        CatalogueRowsRemoved = progress?.CatalogueRowsRemoved ?? 0,
    };
}
