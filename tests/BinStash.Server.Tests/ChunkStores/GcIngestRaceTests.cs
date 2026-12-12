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
using BinStash.Core.Storage.Gc;
using BinStash.Core.Storage.Stats;
using BinStash.Server.Configuration;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Tests.Storage;
using FluentAssertions;
using HotChocolate.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>
/// Garbage collection running against live ingest (audit F07, F09) and its settings (F21).
/// Every race is driven with the collector's phase hooks and barriers, never with sleeps, so each
/// interleaving is the same on every run.
/// </summary>
public sealed class GcIngestRaceTests : IDisposable
{
    private readonly GcHarness _h = new("binstash-gc-race");

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<TestFile> Files(string prefix, int count, int length = 3000, int seed = 0)
        => Enumerable.Range(0, count).Select(i => GcHarness.RandomFile($"{prefix}/f{i}.bin", length, seed == 0 ? null : seed + i)).ToList();

    private static IEnumerable<Hash32> ChunksOf(IEnumerable<TestFile> files)
        => files.SelectMany(static f => f.Chunks()).Select(StoreFixture.HashOf).Distinct();

    // -------------------------------------------------------------------------
    // F07: a release committed after the mark phase read the release list

    [Fact]
    public async Task F07_a_release_finalized_after_the_mark_phase_read_the_releases_keeps_every_object_across_two_runs()
    {
        await _h.PublishAsync("1.0.0", Files("a", 3));

        // Its objects are stored before the run starts (so they lie below the watermark) and the
        // release is committed while the run marks — the window F07 is about.
        var late = Files("late", 3);
        var session = await _h.OpenSessionAsync("2.0.0");
        await _h.UploadAsync(session, late);

        var (first, progress) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point == GcPhasePoint.AfterReleaseListRead)
                (await _h.FinalizeAsync(session, "2.0.0", late)).Should().Be(201);
        });

        first.Status.Should().Be(BackgroundJobStatus.Completed);
        progress.QuarantinedObjects.Should().Be(0, "the late release registered its objects before the sweep reached them");
        (await _h.TombstonesAsync()).Should().BeEmpty();
        foreach (var chunk in ChunksOf(late))
            (await _h.HasChunkRowAsync(chunk)).Should().BeTrue();

        _h.PassRetention();
        var (second, _) = await _h.CollectAsync();
        second.Status.Should().Be(BackgroundJobStatus.Completed);
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    [Fact]
    public async Task F07_a_release_deduplicating_against_content_it_was_told_it_has_survives_when_finalized_during_the_run()
    {
        var shared = Files("shared", 2);
        await _h.PublishAsync("1.0.0", shared);

        // An orphan the run is allowed to quarantine, so the run is not trivially a no-op.
        var orphan = Files("orphan", 1);
        await _h.UploadAsync(await _h.OpenSessionAsync(), orphan);

        // A session that was told it has everything of release 2 except one new file.
        var next = shared.Append(GcHarness.RandomFile("new/x.bin", 2500)).ToList();
        var session = await _h.OpenSessionAsync("2.0.0");
        await _h.UploadAsync(session, next);

        var (_, progress) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point == GcPhasePoint.AfterReleaseListRead)
                (await _h.FinalizeAsync(session, "2.0.0", next)).Should().Be(201);
        });

        progress.QuarantinedObjects.Should().Be(1 + ChunksOf(orphan).Count(), "only the orphan's definition and chunks are garbage");

        _h.PassRetention();
        var reclaimed = await _h.CollectUntilSettledAsync();
        reclaimed.Should().Be(1 + ChunksOf(orphan).Count());
        foreach (var chunk in ChunksOf(orphan))
            (await _h.IsIndexedAsync(chunk)).Should().BeFalse("the orphan is reclaimed");
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    [Fact]
    public async Task F07_a_finalize_after_the_sweep_lifts_what_the_sweep_quarantined_and_the_next_run_keeps_it()
    {
        await _h.PublishAsync("1.0.0", Files("a", 2));
        var late = Files("late", 2);
        var session = await _h.OpenSessionAsync("2.0.0");
        await _h.UploadAsync(session, late);

        var (_, progress) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point == GcPhasePoint.AfterSweep)
                (await _h.FinalizeAsync(session, "2.0.0", late)).Should().Be(201);
        });

        progress.QuarantinedObjects.Should().BeGreaterThan(0, "the session's objects were unreferenced when the sweep reached them");
        (await _h.TombstonesAsync()).Should().BeEmpty("finalize registered, then resurrected them");

        _h.PassRetention();
        await _h.CollectAsync();
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    [Fact]
    public async Task F07_a_finalize_in_flight_when_the_run_starts_is_protected_by_what_it_registered_before()
    {
        await _h.PublishAsync("1.0.0", Files("a", 2));
        var late = Files("late", 2);
        var session = await _h.OpenSessionAsync("2.0.0");
        await _h.UploadAsync(session, late);

        // Pause the finalize at its release-definition write: its file definitions and release
        // definition are registered by then, its chunks are not, and nothing is committed.
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.WrapService = inner => new PausingService(inner) { BeforeReleasePackage = async () => { paused.TrySetResult(); await resume.Task; } };
        var finalize = _h.FinalizeAsync(session, "2.0.0", late);
        await paused.Task;
        _h.WrapService = static s => s;

        var (_, progress) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point != GcPhasePoint.AfterReleaseListRead)
                return;

            resume.TrySetResult();
            (await finalize).Should().Be(201);
        });

        progress.QuarantinedObjects.Should().Be(0);
        _h.PassRetention();
        await _h.CollectAsync();
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    [Fact]
    public async Task A_tombstone_left_on_a_referenced_object_by_an_earlier_run_is_lifted_not_reclaimed()
    {
        var files = Files("a", 2);
        await _h.PublishAsync("1.0.0", files);
        var victim = ChunksOf(files).First();

        // The state the F07 bug left behind: a referenced chunk quarantined (row gone, tombstone
        // past its retention). Marking now reaches it, so reclaim must lift it, not act on it.
        await using (var db = _h.NewDb())
        {
            var row = await db.Chunks.SingleAsync(c => c.Checksum == victim, Ct);
            db.Chunks.Remove(row);
            db.ChunkStoreGcTombstones.Add(new ChunkStoreGcTombstone
            {
                ChunkStoreId = _h.StoreId, Category = GcObjectCategory.Chunk, Checksum = victim, BucketPrefix = victim.ToHexString()[..3],
                RunId = Guid.NewGuid(), QuarantinedAt = DateTimeOffset.UtcNow.AddDays(-3), EligibleAt = DateTimeOffset.UtcNow.AddDays(-2),
                PackFileNo = 0, PackOffset = 0, PackLength = 1, LogicalLength = row.Length, CompressedLength = row.CompressedLength
            });
            await db.SaveChangesAsync(Ct);
        }

        var (_, progress) = await _h.CollectAsync();

        progress.ResurrectedObjects.Should().Be(1);
        progress.ReclaimedObjects.Should().Be(0);
        (await _h.TombstonesAsync()).Should().BeEmpty();
        (await _h.HasChunkRowAsync(victim)).Should().BeTrue("the row is restored as a finalize would restore it");
        (await _h.IsIndexedAsync(victim)).Should().BeTrue();
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    [Fact]
    public async Task A_referenced_object_without_a_catalogue_row_is_never_quarantined_or_reclaimed()
    {
        var files = Files("a", 2);
        await _h.PublishAsync("1.0.0", files);
        var rowless = ChunksOf(files).First();

        // A verify or a failed download removes the row of an object it proves damaged; GC must
        // not read "no row" as "garbage" (StoredContentCheck/CatalogueRows).
        await using (var db = _h.NewDb())
        {
            db.Chunks.Remove(await db.Chunks.SingleAsync(c => c.Checksum == rowless, Ct));
            await db.SaveChangesAsync(Ct);
        }

        var (_, first) = await _h.CollectAsync();
        _h.PassRetention();
        var (_, second) = await _h.CollectAsync();

        first.QuarantinedObjects.Should().Be(0);
        second.ReclaimedObjects.Should().Be(0);
        (await _h.IsIndexedAsync(rowless)).Should().BeTrue();
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    // -------------------------------------------------------------------------
    // F09: a re-upload racing the reclaim of the same object

    /// <summary>An orphan quarantined by one run and past its retention when the next starts.</summary>
    private async Task<TestFile> ExpiredOrphanAsync()
    {
        await _h.PublishAsync("1.0.0", Files("keep", 2));
        var orphan = GcHarness.RandomFile("orphan/o.bin", 4000);
        await _h.UploadAsync(await _h.OpenSessionAsync(), [orphan]);

        var (_, quarantine) = await _h.CollectAsync();
        quarantine.QuarantinedObjects.Should().Be(1 + orphan.Chunks().Count);
        _h.PassRetention();

        // Each test object sits alone in its bucket's only pack, which is the append target: the
        // first reclaiming run seals it, and the next one compacts it (as on a real small store).
        var (_, seal) = await _h.CollectAsync();
        seal.PacksSealed.Should().BeGreaterThan(0);
        seal.ReclaimedObjects.Should().Be(0);
        return orphan;
    }

    [Fact]
    public async Task F09_a_reupload_while_its_old_entry_is_being_compacted_away_stores_a_fresh_copy()
    {
        var orphan = await ExpiredOrphanAsync();
        var bucket = new GcBucketId(GcObjectCategory.Chunk, StoreFixture.HashOf(orphan.Chunks()[0]).ToHexString()[..3]);
        var republished = false;

        var (job, progress) = await _h.CollectAsync(hook: async (point, at) =>
        {
            // The decision is made and the entries condemned; the compaction has not run. A publish
            // of the same content now must not deduplicate against bytes about to be dropped.
            if (point != GcPhasePoint.BeforeCompaction || at != bucket || republished)
                return;

            republished = true;
            await _h.PublishAsync("2.0.0", [orphan]);
        });

        republished.Should().BeTrue();
        job.Status.Should().Be(BackgroundJobStatus.Completed);
        foreach (var chunk in ChunksOf([orphan]))
        {
            (await _h.HasChunkRowAsync(chunk)).Should().BeTrue();
            (await _h.IsIndexedAsync(chunk)).Should().BeTrue("the re-upload's fresh copy survives the compaction");
        }

        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
        progress.ReclaimedObjects.Should().BeGreaterThan(0, "the old copies were still dropped");
    }

    [Theory]
    [InlineData("rest")]
    [InlineData("grpc")]
    public async Task F09_a_reclaim_decision_waits_for_an_upload_whose_row_is_not_committed_yet(string transport)
    {
        var orphan = await ExpiredOrphanAsync();
        var chunk = orphan.Chunks()[0];
        var hash = StoreFixture.HashOf(chunk);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, hash.ToHexString()[..3]);

        // The upload stores the chunk (deduplicating against the quarantined entry) and is paused
        // before it commits the row. The collector reaches that bucket's decision meanwhile.
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? upload = null;
        var compactedWhilePaused = false;

        _h.Coordinator.CollectorWaiting = _ => commit.TrySetResult();

        var (job, _) = await _h.CollectAsync(hook: async (point, at) =>
        {
            if (at != bucket)
                return;

            if (point == GcPhasePoint.BeforeReclaimDecision && upload is null)
            {
                _h.WrapService = inner => new PausingService(inner) { AfterStoreChunk = async h => { if (h == hash) { stored.TrySetResult(); await commit.Task; } } };
                var session = await _h.OpenSessionAsync();
                upload = transport == "grpc" ? _h.UploadChunksGrpcAsync(session, [chunk]) : _h.UploadChunksAsync(session, [chunk]);
                await stored.Task;
                _h.WrapService = static s => s;
            }
            else if (point == GcPhasePoint.BeforeCompaction)
            {
                // Only reachable before the commit if the decision did not wait for the upload.
                compactedWhilePaused = !commit.Task.IsCompleted;
                commit.TrySetResult();
            }
        });

        await upload!;
        compactedWhilePaused.Should().BeFalse("the collector's decision must wait for the in-flight upload");
        job.Status.Should().Be(BackgroundJobStatus.Completed);
        (await _h.HasChunkRowAsync(hash)).Should().BeTrue();
        (await _h.IsIndexedAsync(hash)).Should().BeTrue("a committed row means the bytes must stay");
        (await _h.Store.ReadChunkAsync(hash.ToHexString())).Should().Equal(chunk);
    }

    [Fact]
    public async Task F09_a_finalize_relying_on_a_file_definition_condemned_by_the_reclaim_is_refused_and_a_republish_succeeds()
    {
        // A's chunks in reverse order make B: only B's file definition is garbage, its chunks are live.
        var a = GcHarness.RandomFile("a/a.bin", 4096);
        var b = new TestFile("b/b.bin", a.Chunks().AsEnumerable().Reverse().SelectMany(static c => c).ToArray());
        await _h.PublishAsync("1.0.0", [a]);
        await _h.UploadAsync(await _h.OpenSessionAsync(), [b]);

        (await _h.CollectAsync()).Progress.QuarantinedObjects.Should().Be(1, "only B's definition is unreferenced");
        _h.PassRetention();
        (await _h.CollectAsync()).Progress.PacksSealed.Should().Be(1);

        // A client that finalizes without asking files/missing, after the reclaim condemned B's
        // definition but before the compaction dropped it. The finalize resurrects the row from the
        // tombstone and the reads would still serve the definition; the index-only check refuses.
        var bucket = new GcBucketId(GcObjectCategory.FileDefinition, b.Hash.ToHexString()[..3]);
        int? status = null;
        await _h.CollectAsync(hook: async (point, at) =>
        {
            if (point == GcPhasePoint.BeforeCompaction && at == bucket && status is null)
                status = await _h.FinalizeAsync(await _h.OpenSessionAsync("2.0.0"), "2.0.0", [b]);
        });

        status.Should().Be(409);
        await _h.CollectUntilSettledAsync();
        await _h.PublishAsync("2.0.0", [b]);
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();
    }

    // -------------------------------------------------------------------------
    // F21 and the run's settings

    [Fact]
    public async Task A_run_with_a_retention_below_the_floor_fails_without_touching_anything()
    {
        await ExpiredOrphanAsync();
        var before = await _h.TombstonesAsync();

        var (job, _) = await _h.CollectAsync(retentionHours: 0);

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        job.ErrorDetails.Should().Contain("at least 24 hours");
        (await _h.TombstonesAsync()).Should().HaveCount(before.Count);
    }

    [Fact]
    public void Every_configured_setting_reaches_the_run()
    {
        var configured = new GarbageCollectionOptions
        {
            RetentionWindow = TimeSpan.FromHours(36),
            MinimumRetentionWindow = TimeSpan.FromHours(2),
            ObsoletePackDrainWindow = TimeSpan.FromMinutes(7),
            MinimumPackGarbageRatio = 0.4,
            MaxPacksToCompactPerRun = 3,
            MaxBytesToCompactPerRun = 12345,
            CompactionFreeSpaceReserveFraction = 0.25,
            MergePacksBelowBytes = 777,
            MaxMergedPackBytes = 8888,
            SealAppendPackForCompaction = false,
        };

        var service = _h.NewGcService(configured);
        var options = service.BuildOptions(new ChunkStoreGcJobData { ChunkStoreId = _h.StoreId, DryRun = true, RetentionHoursOverride = 3 });

        foreach (var property in typeof(GarbageCollectionOptions).GetProperties().Where(static p => p.Name is not nameof(GarbageCollectionOptions.Schedule)))
        {
            var expected = property.Name switch
            {
                nameof(GarbageCollectionOptions.RetentionWindow) => TimeSpan.FromHours(3),
                nameof(GarbageCollectionOptions.DryRun) => true,
                _ => property.GetValue(configured)
            };

            property.GetValue(options).Should().Be(expected, $"{property.Name} must reach the run");
        }

        // Every property was set to something other than its default above, so this proves the
        // copy is complete (a new setting must be added to Clone and here).
        foreach (var property in typeof(GarbageCollectionOptions).GetProperties().Where(static p => p.Name is not (nameof(GarbageCollectionOptions.Schedule) or nameof(GarbageCollectionOptions.DryRun) or nameof(GarbageCollectionOptions.SkipReclaim))))
            property.GetValue(configured).Should().NotBe(property.GetValue(new GarbageCollectionOptions()), $"{property.Name} is set to a non-default value by this test");
    }

    [Fact]
    public async Task A_dry_run_reports_what_would_be_quarantined_and_reclaimed_and_changes_nothing()
    {
        var orphan = await ExpiredOrphanAsync();
        var second = GcHarness.RandomFile("orphan/second.bin", 2000);
        await _h.UploadAsync(await _h.OpenSessionAsync(), [second]);
        var tombstones = await _h.TombstonesAsync();

        var (job, progress) = await _h.CollectAsync(dryRun: true);

        job.Status.Should().Be(BackgroundJobStatus.Completed);
        progress.QuarantinedObjects.Should().Be(1 + second.Chunks().Count, "the new orphan would be quarantined");
        progress.ReclaimedObjects.Should().Be(tombstones.Count, "the expired orphan would be reclaimed");
        progress.ReclaimedBytes.Should().BeGreaterThan(0);
        (await _h.TombstonesAsync()).Should().HaveCount(tombstones.Count);
        foreach (var chunk in ChunksOf([orphan, second]))
            (await _h.IsIndexedAsync(chunk)).Should().BeTrue("a dry run changes nothing");
    }

    // -------------------------------------------------------------------------
    // End to end

    [Fact]
    public async Task End_to_end_publish_collect_publish_during_collection_collect_again_every_release_installs_identically()
    {
        // Releases with shared and unique content.
        var common = Files("common", 3, seed: 100);
        await _h.PublishAsync("1.0.0", [.. common, .. Files("u1", 2)]);
        await _h.PublishAsync("1.1.0", [.. common, .. Files("u2", 2)]);
        await _h.PublishAsync("1.2.0", [.. common.Take(2), .. Files("u3", 1)]);

        // Truly orphaned data: two abandoned sessions.
        var orphans = Files("orphan", 3);
        await _h.UploadAsync(await _h.OpenSessionAsync(), orphans.Take(2).ToList());
        await _h.UploadAsync(await _h.OpenSessionAsync(), orphans.Skip(2).ToList());

        // Run 1, with publishes landing in the middle of it.
        var duringMark = Files("mark", 2);
        var duringSweep = Files("sweep", 1);
        var (run1, p1) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point == GcPhasePoint.AfterReleaseListRead)
                await _h.PublishAsync("2.0.0", [.. common, .. duringMark]);
            else if (point == GcPhasePoint.AfterSweep)
                await _h.PublishAsync("2.1.0", [.. duringMark, .. duringSweep]);
        });
        run1.Status.Should().Be(BackgroundJobStatus.Completed);
        p1.QuarantinedObjects.Should().Be(orphans.Count + ChunksOf(orphans).Count(), "exactly the orphans are quarantined");
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();

        // Run 2 after the retention window, with a publish during the reclaim.
        _h.PassRetention();
        var duringReclaim = Files("reclaim", 1);
        var published = false;
        var (run2, p2) = await _h.CollectAsync(hook: async (point, _) =>
        {
            if (point == GcPhasePoint.BeforeCompaction && !published)
            {
                published = true;
                await _h.PublishAsync("3.0.0", [.. common, .. duringReclaim, orphans[0]]);
            }
        });

        run2.Status.Should().Be(BackgroundJobStatus.Completed);
        published.Should().BeTrue();
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();

        // Run 2 sealed the orphans' packs (each is its bucket's append target); later runs compact.
        var reclaimed = p2.ReclaimedObjects + await _h.CollectUntilSettledAsync();
        reclaimed.Should().Be(orphans.Count - 1 + ChunksOf(orphans.Skip(1)).Except(ChunksOf([orphans[0]])).Count(),
            "every orphan nobody republished is reclaimed");
        await _h.AssertEveryReleaseInstallsIdenticallyAsync();

        // The orphans nobody republished are gone from the index; the republished one is not.
        foreach (var chunk in ChunksOf(orphans.Skip(1)).Except(ChunksOf([orphans[0]])))
            (await _h.IsIndexedAsync(chunk)).Should().BeFalse();
        foreach (var chunk in ChunksOf([orphans[0]]))
            (await _h.IsIndexedAsync(chunk)).Should().BeTrue();

        // And the store verifies clean.
        await using var db = _h.NewDb();
        var verifyJob = new BackgroundJob
        {
            Id = Guid.NewGuid(), JobType = BackgroundJobTypes.ChunkStoreVerify, CreatedAt = DateTimeOffset.UtcNow,
            JobData = JsonSerializer.Serialize(new ChunkStoreVerifyJobData { ChunkStoreId = _h.StoreId })
        };
        db.BackgroundJobs.Add(verifyJob);
        await db.SaveChangesAsync(Ct);
        await new ChunkStoreVerifyService(db, new GcHarness.FixedStorageFactory(_h.Storage), new NoTopics(),
            Options.Create(new ChunkStoreVerifySettings()), NullLogger<ChunkStoreVerifyService>.Instance).ExecuteAsync(verifyJob.Id, Ct);
        var verified = await db.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == verifyJob.Id, Ct);
        verified.Status.Should().Be(BackgroundJobStatus.Completed, verified.ErrorDetails);
        JsonSerializer.Deserialize<ChunkStoreVerifyProgressData>(verified.ProgressData!)!.BadObjects.Should().Be(0);
    }

    private sealed class NoTopics : ITopicEventSender
    {
        public ValueTask SendAsync<TMessage>(string topicName, TMessage message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }
}

/// <summary>Pauses the real chunk-store service at chosen points, to interleave a request deterministically.</summary>
internal sealed class PausingService(IChunkStoreService inner) : IChunkStoreService
{
    public Func<Hash32, Task>? AfterStoreChunk { get; init; }
    public Func<Task>? BeforeReleasePackage { get; init; }

    public async Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(ChunkStore store, string chunkId, ReadOnlyMemory<byte> chunkData)
    {
        var result = await inner.StoreChunkAsync(store, chunkId, chunkData);
        if (AfterStoreChunk is not null)
            await AfterStoreChunk(Hash32.FromHexString(chunkId));
        return result;
    }

    public async Task<bool> StoreReleasePackageAsync(ChunkStore store, ReadOnlyMemory<byte> packageData)
    {
        if (BeforeReleasePackage is not null)
            await BeforeReleasePackage();
        return await inner.StoreReleasePackageAsync(store, packageData);
    }

    public Task<IReadOnlyList<Hash32>> FindChunksNotStoredAsync(ChunkStore store, IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken = default) => inner.FindChunksNotStoredAsync(store, hashes, cancellationToken);
    public Task<IReadOnlyList<Hash32>> FindFileDefinitionsNotStoredAsync(ChunkStore store, IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken = default) => inner.FindFileDefinitionsNotStoredAsync(store, hashes, cancellationToken);
    public Task<byte[]?> RetrieveChunkAsync(ChunkStore store, string chunkId) => inner.RetrieveChunkAsync(store, chunkId);
    public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ChunkStore store, ReadOnlyMemory<byte> data) => inner.StoreFileDefinitionAsync(store, data);
    public Task<byte[]?> RetrieveFileDefinitionAsync(ChunkStore store, string fileHash) => inner.RetrieveFileDefinitionAsync(store, fileHash);
    public Task<bool> ReplaceFileDefinitionAsync(ChunkStore store, ReadOnlyMemory<byte> recordBlob, string reason) => inner.ReplaceFileDefinitionAsync(store, recordBlob, reason);
    public Task<byte[]?> RetrieveReleasePackageAsync(ChunkStore store, string packageId) => inner.RetrieveReleasePackageAsync(store, packageId);
    public Task<bool> DeleteReleasePackageAsync(ChunkStore store, string packageId) => inner.DeleteReleasePackageAsync(store, packageId);
    public Task<bool> RebuildStorageAsync(ChunkStore store) => inner.RebuildStorageAsync(store);
    public Task<bool> RebuildStorageWithProgressAsync(ChunkStore store, IProgress<bool> progress, CancellationToken cancellationToken) => inner.RebuildStorageWithProgressAsync(store, progress, cancellationToken);
    public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(ChunkStore store, IReadOnlyCollection<string> fileHashes) => inner.RetrieveFileDefinitionsAsync(store, fileHashes);
    public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(ChunkStore store, IReadOnlyCollection<string> packageIds) => inner.RetrieveReleasePackagesAsync(store, packageIds);
    public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync(ChunkStore store) => inner.GetPhysicalStatsAsync(store);
}
