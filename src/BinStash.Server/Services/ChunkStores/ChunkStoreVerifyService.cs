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
using BinStash.Server.GraphQL;
using BinStash.Server.Services.Reachability;
using BinStash.Server.Services.ReleaseUpgrade;
using HotChocolate.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Services.ChunkStores;

/// <summary>
/// Executes a <c>ChunkStoreVerify</c> job: a read-only integrity check of one chunk store.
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
/// </list>
///
/// <para>
/// Nothing is modified: no repair, no catalogue change. Findings and affected releases are
/// recorded in the job's <see cref="BackgroundJob.ErrorDetails"/> and logged; the job ends
/// <c>Failed</c> when anything is wrong so it stands out in the job list.
/// </para>
/// </summary>
public sealed class ChunkStoreVerifyService
{
    private const int PersistEvery = 64;
    private const int MaxRecordedFindings = 500;

    private readonly BinStashDbContext _db;
    private readonly IChunkStoreStorageFactory _storageFactory;
    private readonly ITopicEventSender _eventSender;
    private readonly ILogger<ChunkStoreVerifyService> _logger;

    public ChunkStoreVerifyService(BinStashDbContext db, IChunkStoreStorageFactory storageFactory, ITopicEventSender eventSender, ILogger<ChunkStoreVerifyService> logger)
    {
        _db = db;
        _storageFactory = storageFactory;
        _eventSender = eventSender;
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
            await MapAffectedReleasesAsync(storage, store.Id, findings, affected, progress, job, jobData, cancellationToken);

            progress.Phase = "Completed";
            var details = affected.Select(static a => (object)new { Error = $"affected release {a}" })
                .Concat(findings.Take(MaxRecordedFindings).Select(static f => (object)new { Error = f.ToString() }))
                .ToList();

            // A torn tail already scheduled to be cut at the bucket's next write holds no object;
            // after a crash every cold bucket would otherwise fail the verify until it is written to.
            var clean = affected.Count == 0 && findings.All(static f => f.Kind == StoreVerifyFindingKinds.PendingTailRepair);
            await FinishAsync(job, jobData, progress, clean ? BackgroundJobStatus.Completed : BackgroundJobStatus.Failed, details);

            _logger.Log(clean ? LogLevel.Information : LogLevel.Error,
                "Verify job {JobId} {Result}: {Entries} entries / {Bytes} bytes in {Buckets} buckets verified; {Findings} finding(s), {BadObjects} bad object(s), {Missing} referenced chunk(s) missing, {Affected} of {Releases} release variant(s) affected",
                jobId, clean ? "passed" : "FAILED", progress.EntriesVerified, progress.BytesVerified, progress.ProcessedBuckets,
                progress.Findings, progress.BadObjects, progress.MissingChunks, progress.AffectedReleases, progress.TotalReleases);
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
    private async Task MapAffectedReleasesAsync(
        IChunkStoreStorage storage, Guid chunkStoreId, List<StoreVerifyFinding> findings, List<string> affected,
        ChunkStoreVerifyProgressData progress, BackgroundJob job, ChunkStoreVerifyJobData? jobData, CancellationToken ct)
    {
        if (storage.GarbageCollector is not { } collector)
            return;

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
                affected.Add($"{root.Describe()}: {reason}");
                progress.AffectedReleases = affected.Count;
                _logger.LogError("Verify job {JobId}: release {Release} is affected: {Reason}", job.Id, root.Describe(), reason);
            }

            progress.CheckedReleases++;
            if (progress.CheckedReleases % PersistEvery == 0)
                await PersistAsync(job, jobData, progress);
        }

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
    };
}
