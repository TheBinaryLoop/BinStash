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

using BinStash.Contracts.Hashing;
using BinStash.Core.Entities;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Storage;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Behavioural tests for the online garbage collector's storage half.
///
/// <para>
/// These run against a real on-disk store with a deliberately tiny pack rotation size, because
/// the properties worth testing here are all about what happens across pack file boundaries:
/// which pack is safe to rewrite, whether a reader survives one being replaced, and whether the
/// index still resolves afterwards.
/// </para>
/// </summary>
public sealed class ObjectStoreGarbageCollectorTests : IDisposable
{
    /// <summary>
    /// Small enough that a handful of chunks spans several pack files, which is what lets most
    /// of these tests reach the compaction path directly rather than by way of a seal — the
    /// pack currently being appended to is never rewritten in place.
    /// </summary>
    private const long TinyPackSize = 512;

    /// <summary>
    /// Large enough that everything a test writes lands in one pack, so the bucket's only pack
    /// is also its append target. That is the shape a real store settles into below the 4 GiB
    /// rollover, and the shape that used to make its garbage permanently unreclaimable.
    /// </summary>
    private const long OnePackSize = 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-gc-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    /// <summary>The ambient test cancellation token, so a hung run is interruptible.</summary>
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ObjectStore NewStore(long maxPackSize = TinyPackSize)
        => new(_root, maxOpenHandlers: 32, maxPackSize: maxPackSize);

    // -----------------------------------------------------------------------
    // Helpers

    private static Hash32 HashOf(byte[] payload) => new(Blake3.Hasher.Hash(payload).AsSpan());

    /// <summary>
    /// Finds <paramref name="count"/> distinct payloads whose hashes all land in one prefix
    /// bucket. Content addressing scatters chunks across 4096 buckets, and the collector works
    /// per bucket, so a test that wants several objects in the same bucket has to go looking.
    /// </summary>
    private static (string Prefix, List<byte[]> Payloads) PayloadsInOneBucket(int count, int payloadSize = 64)
    {
        var byPrefix = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);

        for (var i = 0; i < 500_000; i++)
        {
            var payload = new byte[payloadSize];
            BitConverter.TryWriteBytes(payload, i);
            // Fill the rest so the chunks do not compress down to identical sizes.
            for (var j = 4; j < payloadSize; j++)
                payload[j] = (byte)((i * 31 + j) & 0xFF);

            var prefix = HashOf(payload).ToHexString()[..3];

            if (!byPrefix.TryGetValue(prefix, out var list))
                byPrefix[prefix] = list = [];

            list.Add(payload);

            if (list.Count == count)
                return (prefix, list);
        }

        throw new InvalidOperationException($"Could not find {count} payloads sharing a prefix bucket.");
    }

    // -----------------------------------------------------------------------

    [Fact]
    public async Task Watermark_excludes_objects_written_after_it_was_taken()
    {
        var (prefix, payloads) = PayloadsInOneBucket(4);
        await using var store = NewStore();

        await store.WriteChunkAsync(payloads[0]);
        await store.WriteChunkAsync(payloads[1]);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        // Written after the watermark: an ingest landing mid-run must be invisible to that run.
        await store.WriteChunkAsync(payloads[2]);
        await store.WriteChunkAsync(payloads[3]);

        var visible = new List<Hash32>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            visible.Add(entry.Hash);

        visible.Should().BeEquivalentTo([HashOf(payloads[0]), HashOf(payloads[1])]);
    }

    [Fact]
    public async Task Watermark_on_an_empty_bucket_yields_no_candidates()
    {
        var (prefix, payloads) = PayloadsInOneBucket(1);
        await using var store = NewStore();

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        await store.WriteChunkAsync(payloads[0]);

        var visible = new List<Hash32>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            visible.Add(entry.Hash);

        visible.Should().BeEmpty("nothing existed when the run started, so nothing it can see is collectable");
    }

    [Fact]
    public async Task Duplicate_write_reports_the_stored_size_so_a_stale_catalogue_can_heal()
    {
        var (_, payloads) = PayloadsInOneBucket(1);
        await using var store = NewStore();

        var first = await store.WriteChunkAsync(payloads[0]);
        var second = await store.WriteChunkAsync(payloads[0]);

        first.WasNew.Should().BeTrue();
        second.WasNew.Should().BeFalse();
        second.Length.Should().Be(first.Length,
            "a caller re-inserting a catalogue row for content that is already stored still needs its size");
    }

    [Fact]
    public async Task Reclaim_drops_doomed_objects_and_keeps_everything_else_readable()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        // Every pack but the one still being appended to is fair game.
        var appendPack = stored.Max(static s => s.FileNo);
        var doomed = stored.Where(s => s.FileNo < appendPack).Take(2).ToList();
        doomed.Should().NotBeEmpty("the tiny pack size should have rotated several sealed packs");

        var options = new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 };
        var result = await collector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);

        result.ReclaimedHashes.Should().BeEquivalentTo(doomed.Select(static d => d.Hash));

        var doomedHashes = doomed.Select(static d => d.Hash).ToHashSet();

        foreach (var payload in payloads)
        {
            var hash = HashOf(payload);

            if (doomedHashes.Contains(hash))
            {
                var read = async () => await store.ReadChunkAsync(hash.ToHexString());
                await read.Should().ThrowAsync<KeyNotFoundException>("reclaimed content must stop resolving");
            }
            else
            {
                var read = await store.ReadChunkAsync(hash.ToHexString());
                read.Should().Equal(payload, "copy-forward compaction must not disturb surviving content");
            }
        }
    }

    [Fact]
    public async Task Reclaim_defers_objects_in_the_pack_still_being_appended_to()
    {
        var (prefix, payloads) = PayloadsInOneBucket(4);

        // One huge pack: everything lands in the file the writer is still appending to.
        await using var store = NewStore(maxPackSize: 16 * 1024 * 1024);

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        var result = await collector.ReclaimAsync(bucket, stored, new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);

        result.ReclaimedHashes.Should().BeEmpty();
        result.DeferredObjects.Should().Be(stored.Count,
            "rewriting the pack the writer is appending to would race the writer, so it waits for a later run");

        foreach (var payload in payloads)
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }

    [Fact]
    public async Task Reclaim_leaves_a_pack_alone_until_enough_of_it_is_dead()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        var appendPack = stored.Max(static s => s.FileNo);
        var doomed = stored.Where(s => s.FileNo < appendPack).Take(1).ToList();

        // A ratio no partially-dead pack can reach: rewriting would cost more I/O than it frees.
        // Size-based merging is switched off so this exercises the ratio gate on its own —
        // these packs are tiny, so consolidation would otherwise rewrite them for its own
        // reasons and the gate under test would never be the deciding factor.
        var result = await collector.ReclaimAsync(
            bucket,
            doomed,
            new GarbageCollectionOptions { MinimumPackGarbageRatio = 1.1, MergePacksBelowBytes = 0 },
            GcCompactionBudget.Unlimited,
            Ct);

        result.ReclaimedHashes.Should().BeEmpty();
        result.DeferredObjects.Should().Be(doomed.Count);
    }

    [Fact]
    public async Task Superseded_packs_survive_a_drain_window_and_are_then_deleted()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        var appendPack = stored.Max(static s => s.FileNo);
        var doomed = stored.Where(s => s.FileNo < appendPack).ToList();
        doomed.Should().NotBeEmpty();

        await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);

        var packCountAfterReclaim = CountPackFiles();

        // A reader may still be holding an address into a superseded pack, so nothing is
        // unlinked until the drain window has passed.
        var early = await collector.PurgeObsoletePacksAsync(TimeSpan.FromHours(1), Ct);
        early.PacksDeleted.Should().Be(0);
        early.PacksStillDraining.Should().BeGreaterThan(0);
        CountPackFiles().Should().Be(packCountAfterReclaim);

        var late = await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        late.PacksDeleted.Should().BeGreaterThan(0);
        late.BytesFreed.Should().BeGreaterThan(0);
        CountPackFiles().Should().BeLessThan(packCountAfterReclaim);

        // Purging is self-validating rather than marker-driven, so repeating it is a no-op.
        var again = await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        again.PacksDeleted.Should().Be(0);

        var survivors = payloads.Where(p => !doomed.Select(static d => d.Hash).Contains(HashOf(p)));
        foreach (var payload in survivors)
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }

    [Fact]
    public async Task Reads_and_writes_continue_correctly_while_a_bucket_is_being_reclaimed()
    {
        var (prefix, payloads) = PayloadsInOneBucket(24);
        await using var store = NewStore();

        var initial = payloads.Take(16).ToList();
        foreach (var payload in initial)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        var appendPack = stored.Max(static s => s.FileNo);
        var doomedHashes = stored.Where(s => s.FileNo < appendPack).Take(4).Select(static s => s.Hash).ToHashSet();
        var doomed = stored.Where(s => doomedHashes.Contains(s.Hash)).ToList();
        doomed.Should().NotBeEmpty();

        var survivors = initial.Where(p => !doomedHashes.Contains(HashOf(p))).ToList();
        var newcomers = payloads.Skip(16).ToList();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Hammer the bucket from both sides while the collector rewrites pack files underneath.
        var readerFailure = null as Exception;
        var reader = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    foreach (var payload in survivors)
                    {
                        var read = await store.ReadChunkAsync(HashOf(payload).ToHexString());
                        if (!read.SequenceEqual(payload))
                            throw new InvalidOperationException("A concurrent read observed corrupted content.");
                    }
                }
            }
            catch (Exception ex)
            {
                readerFailure = ex;
            }
        }, Ct);

        var writer = Task.Run(async () =>
        {
            foreach (var payload in newcomers)
                await store.WriteChunkAsync(payload);
        }, Ct);

        var result = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);

        await writer;
        await stop.CancelAsync();
        await reader;

        readerFailure.Should().BeNull("reads must never observe a torn or missing pack entry during reclaim");
        result.ReclaimedHashes.Should().NotBeEmpty();

        foreach (var payload in survivors.Concat(newcomers))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);

        foreach (var hash in doomedHashes)
        {
            var read = async () => await store.ReadChunkAsync(hash.ToHexString());
            await read.Should().ThrowAsync<KeyNotFoundException>();
        }
    }

    [Fact]
    public async Task Reclaimed_content_can_be_written_again_from_scratch()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        var appendPack = stored.Max(static s => s.FileNo);
        var doomed = stored.Where(s => s.FileNo < appendPack).Take(1).ToList();
        doomed.Should().NotBeEmpty();

        await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);

        // This is the recovery path a client takes after being told the content is missing.
        var revived = payloads.Single(p => HashOf(p) == doomed[0].Hash);
        var rewrite = await store.WriteChunkAsync(revived);

        rewrite.WasNew.Should().BeTrue();
        (await store.ReadChunkAsync(doomed[0].Hash.ToHexString())).Should().Equal(revived);
    }


    // -----------------------------------------------------------------------
    // Sealing the append target

    /// <summary>
    /// Collects the bucket's objects as the collector sees them.
    /// </summary>
    private static async Task<List<GcObjectRef>> StoredObjectsAsync(ObjectStore store, GcBucketId bucket)
    {
        var collector = store.GarbageCollector;
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);

        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);

        return stored;
    }

    [Fact]
    public async Task Garbage_in_a_single_pack_bucket_is_sealed_and_then_reclaimed_by_the_next_run()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore(OnePackSize);

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var stored = await StoredObjectsAsync(store, bucket);
        stored.Should().OnlyContain(s => s.FileNo == 0, "the whole bucket has to fit one pack for this to be the case under test");

        var doomed = stored.Take(4).ToList();
        var doomedHashes = doomed.Select(static d => d.Hash).ToHashSet();

        // First run: the only pack is the append target, so nothing can be rewritten yet. The
        // run is not idle though — it seals, which is what makes the next one able to collect.
        var first = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);

        first.PacksSealed.Should().Be(1);
        first.ReclaimedHashes.Should().BeEmpty();
        first.DeferredObjects.Should().Be(doomed.Count);
        first.Warnings.Should().BeEmpty("a seal is orderly progress, not a failure to report");

        // Second run: the sealed pack is an ordinary candidate now.
        var second = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);

        second.ReclaimedHashes.Should().BeEquivalentTo(doomedHashes);
        second.ReclaimedBytes.Should().BeGreaterThan(0);
        second.PacksSealed.Should().Be(0, "the new append target is empty and has no garbage to seal for");

        foreach (var payload in payloads.Where(p => !doomedHashes.Contains(HashOf(p))))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }

    [Fact]
    public async Task A_sealed_bucket_still_accepts_writes_and_serves_them()
    {
        var (prefix, payloads) = PayloadsInOneBucket(12);
        await using var store = NewStore(OnePackSize);

        var initial = payloads.Take(8).ToList();
        foreach (var payload in initial)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var stored = await StoredObjectsAsync(store, bucket);
        var doomed = stored.Take(4).ToList();

        var sealResult = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);
        sealResult.PacksSealed.Should().Be(1);

        // The seal redirects appends to a fresh pack; ingest must not notice.
        foreach (var payload in payloads.Skip(8))
            await store.WriteChunkAsync(payload);

        await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);

        var doomedHashes = doomed.Select(static d => d.Hash).ToHashSet();
        foreach (var payload in payloads.Where(p => !doomedHashes.Contains(HashOf(p))))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }

    [Fact]
    public async Task A_pack_below_the_garbage_ratio_is_not_sealed()
    {
        var (prefix, payloads) = PayloadsInOneBucket(16);
        await using var store = NewStore(OnePackSize);

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var stored = await StoredObjectsAsync(store, bucket);

        // One object in sixteen is far below the 0.25 default: rewriting would cost more than
        // it returns, and sealing now would only strand a mostly-live pack.
        var doomed = stored.Take(1).ToList();

        var result = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);

        result.PacksSealed.Should().Be(0);
        result.ReclaimedHashes.Should().BeEmpty();
        result.DeferredObjects.Should().Be(1);
    }

    [Fact]
    public async Task Sealing_can_be_disabled()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using var store = NewStore(OnePackSize);

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var stored = await StoredObjectsAsync(store, bucket);
        var doomed = stored.Take(4).ToList();
        var options = new GarbageCollectionOptions { SealAppendPackForCompaction = false };

        var first  = await collector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);
        var second = await collector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);

        first.PacksSealed.Should().Be(0);
        second.ReclaimedHashes.Should().BeEmpty("without a seal the append target is never collectable");
        second.DeferredObjects.Should().Be(doomed.Count);
    }


    [Fact]
    public async Task Small_packs_are_merged_so_a_buckets_file_count_comes_back_down()
    {
        var (prefix, payloads) = PayloadsInOneBucket(24);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        // The tiny pack size leaves this bucket holding many part-full packs — the shape a store
        // drifts into as compaction rewrites survivors into successor files.
        var before = CountPackFiles();
        before.Should().BeGreaterThan(2);

        // One dead object in one pack — far below the garbage ratio, so it buys at most a single
        // rewrite. Every other pack here is picked up purely because it is small, which is the
        // behaviour under test.
        var stored = await StoredObjectsAsync(store, bucket);
        var doomed = stored.Take(1).ToList();

        var result = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);
        result.PacksCompacted.Should().BeGreaterThan(1, "packs with no garbage of their own were folded in");

        await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);

        CountPackFiles().Should().BeLessThan(before, "consolidation is the only thing that brings the count down");

        var doomedHashes = doomed.Select(static d => d.Hash).ToHashSet();
        foreach (var payload in payloads.Where(p => !doomedHashes.Contains(HashOf(p))))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }


    /// <summary>Highest pack number currently on disk, across the whole store.</summary>
    private int HighestPackNumber()
        => Directory.EnumerateFiles(_root, "*.pack", SearchOption.AllDirectories)
            .Select(static path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var dash = name.LastIndexOf('-');
                return dash >= 0 && int.TryParse(name[(dash + 1)..], out var n) ? n : -1;
            })
            .DefaultIfEmpty(-1)
            .Max();

    [Fact]
    public async Task Pack_numbers_are_reused_so_they_do_not_climb_with_every_cycle()
    {
        var (prefix, payloads) = PayloadsInOneBucket(64);
        await using var store = NewStore();

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var live = new List<byte[]>();
        var reclaimed = new HashSet<Hash32>();
        var next = 0;

        // Eight rounds of the real cycle — write, collect, purge — each of which allocates at
        // least one output pack. Highest-plus-one numbering would leave the names climbing past
        // the number of files the bucket actually holds; drawing from the free set must not.
        // Sealing is on (the default): a sealed pack carries a .sealed marker and is never adopted
        // again, so its successor takes the lowest free number like every other pack.
        var options = new GarbageCollectionOptions();
        for (var cycle = 0; cycle < 8; cycle++)
        {
            for (var i = 0; i < 8 && next < payloads.Count; i++, next++)
            {
                await store.WriteChunkAsync(payloads[next]);
                live.Add(payloads[next]);
            }

            var stored = await StoredObjectsAsync(store, bucket);
            var doomed = stored.Where(x => !reclaimed.Contains(x.Hash)).Take(4).ToList();

            var result = await collector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);
            foreach (var hash in result.ReclaimedHashes)
                reclaimed.Add(hash);

            await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        }

        var packCount = CountPackFiles();
        HighestPackNumber().Should().BeLessThan(
            packCount + 4,
            "numbers freed by a merge are handed out again, so they stay near the pack count rather than tracking how many cycles have run");

        foreach (var payload in live.Where(p => !reclaimed.Contains(HashOf(p))))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }


    // -----------------------------------------------------------------------
    // The run-wide compaction budget

    [Fact]
    public async Task A_spent_budget_defers_the_rest_instead_of_rewriting_it()
    {
        var (prefix, payloads) = PayloadsInOneBucket(24);
        await using var store = NewStore();

        foreach (var payload in payloads)
            await store.WriteChunkAsync(payload);

        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        var stored = await StoredObjectsAsync(store, bucket);
        var appendPack = stored.Max(static s => s.FileNo);
        var doomed = stored.Where(s => s.FileNo < appendPack).ToList();
        doomed.Should().NotBeEmpty();

        // Room for one pack only. Compaction has to stop after it rather than working through
        // the bucket, because every source it takes on is space the volume carries twice.
        var budget = new GcCompactionBudget(bytes: 1, packs: 1);
        var options = new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 };

        var result = await collector.ReclaimAsync(bucket, doomed, options, budget, Ct);

        result.PacksCompacted.Should().BeLessThanOrEqualTo(1);
        result.DeferredObjects.Should().BeGreaterThan(0, "what the budget refused keeps its tombstones");
        budget.IsExhausted.Should().BeTrue();

        // Deferring is not losing: a later run with room finishes the job.
        var second = await collector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);
        second.ReclaimedHashes.Count.Should().BeGreaterThan(0);

        var reclaimed = result.ReclaimedHashes.Concat(second.ReclaimedHashes).ToHashSet();
        foreach (var payload in payloads.Where(p => !reclaimed.Contains(HashOf(p))))
            (await store.ReadChunkAsync(HashOf(payload).ToHexString())).Should().Equal(payload);
    }

    [Fact]
    public void A_pack_larger_than_the_whole_budget_is_still_collectable()
    {
        var budget = new GcCompactionBudget(bytes: 100, packs: 8);

        // Refusing outright would make an oversized pack permanently uncollectable, which is the
        // same class of bug as never rewriting the append target.
        budget.TryReserve(1_000_000).Should().BeTrue("the first reservation of a run always goes through");
        budget.TryReserve(1).Should().BeFalse("but it has spent the run");
    }

    [Fact]
    public void The_budget_stops_handing_out_packs_once_its_count_runs_out()
    {
        var budget = new GcCompactionBudget(bytes: long.MaxValue, packs: 2);

        budget.TryReserve(10).Should().BeTrue();
        budget.TryReserve(10).Should().BeTrue();
        budget.TryReserve(10).Should().BeFalse();
        budget.IsExhausted.Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // F08: the watermark against lowest-free pack numbering (audit experiments E10, E10b)

    private string BucketDir(string prefix) => Path.Combine(_root, "Chunks", prefix[..2]);
    private string[] Packs(string prefix) => !Directory.Exists(BucketDir(prefix)) ? [] : Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}-*.pack");
    private string PackPath(string prefix, int no) => Path.Combine(BucketDir(prefix), $"chunks{prefix}-{no}.pack");

    private static async Task<List<Hash32>> CandidatesAsync(IChunkStoreGarbageCollector collector, GcBucketId bucket, GcBucketWatermark watermark)
    {
        var candidates = new List<Hash32>();
        await foreach (var e in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            candidates.Add(e.Hash);
        return candidates;
    }

    /// <summary>
    /// E10: pack 0 is compacted away and purged, the append pack rolls over onto the freed number
    /// 0, and a run starts. A write during the run landed in pack 0 — below the old "highest pack"
    /// watermark — and was a sweep candidate.
    /// </summary>
    [Fact]
    public async Task E10_a_write_after_the_watermark_is_no_candidate_after_a_low_pack_number_was_reused()
    {
        var (prefix, payloads) = PayloadsInOneBucket(60);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(TinyPackSize);
        var collector = store.GarbageCollector;

        var next = 0;
        while (Packs(prefix).Length < 3)
            await store.WriteChunkAsync(payloads[next++]);

        var wm0 = await collector.SnapshotWatermarkAsync(bucket, Ct);
        var inPack0 = new List<GcObjectRef>();
        await foreach (var e in collector.EnumerateBucketAsync(bucket, wm0, Ct))
            if (e.FileNo == 0) inPack0.Add(e);
        await collector.ReclaimAsync(bucket, inPack0,
            new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 }, GcCompactionBudget.Unlimited, Ct);
        await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);

        while (!File.Exists(PackPath(prefix, 0)) && next < payloads.Count - 1)
            await store.WriteChunkAsync(payloads[next++]);
        File.Exists(PackPath(prefix, 0)).Should().BeTrue("the append pack rolled over onto the freed number 0");

        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        var late = payloads[next];
        await store.WriteChunkAsync(late);

        var candidates = await CandidatesAsync(collector, bucket, watermark);
        candidates.Should().NotContain(HashOf(late), "it was written after the run started");
        candidates.Should().NotBeEmpty("everything written before the snapshot is still a candidate");
    }

    /// <summary>
    /// E10b: one seal and one compaction leave packs 0 (retired), 1 (append) and 2 (compaction
    /// output). The old watermark was pack 2, so a write to pack 1 during a run was a candidate.
    /// </summary>
    [Fact]
    public async Task E10b_a_write_after_the_watermark_is_no_candidate_after_one_seal_and_one_compaction()
    {
        var (prefix, payloads) = PayloadsInOneBucket(12);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(OnePackSize);
        var collector = store.GarbageCollector;
        var options = new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 };

        for (var i = 0; i < 8; i++) await store.WriteChunkAsync(payloads[i]);

        async Task<List<GcObjectRef>> DoomHalfOfPack0()
        {
            var wm = await collector.SnapshotWatermarkAsync(bucket, Ct);
            var all = new List<GcObjectRef>();
            await foreach (var e in collector.EnumerateBucketAsync(bucket, wm, Ct))
                if (e.FileNo == 0) all.Add(e);
            return all.Take(4).ToList();
        }

        await collector.ReclaimAsync(bucket, await DoomHalfOfPack0(), options, GcCompactionBudget.Unlimited, Ct);
        await store.WriteChunkAsync(payloads[8]);
        await collector.ReclaimAsync(bucket, await DoomHalfOfPack0(), options, GcCompactionBudget.Unlimited, Ct);
        Packs(prefix).Select(Path.GetFileName).Should().BeEquivalentTo([$"chunks{prefix}-0.pack", $"chunks{prefix}-1.pack", $"chunks{prefix}-2.pack"],
            "the shape E10b needs: the append pack (1) numbered below the compaction output (2)");

        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        await store.WriteChunkAsync(payloads[9]);

        var candidates = await CandidatesAsync(collector, bucket, watermark);
        candidates.Should().NotContain(HashOf(payloads[9]));
        candidates.Should().Contain(HashOf(payloads[8]), "written to the append pack before the snapshot");
    }

    [Fact]
    public async Task A_pack_created_after_the_watermark_contributes_no_candidates()
    {
        var (prefix, payloads) = PayloadsInOneBucket(30);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(TinyPackSize);
        var collector = store.GarbageCollector;

        await store.WriteChunkAsync(payloads[0]);
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        var packsAtSnapshot = Packs(prefix).Length;

        var next = 1;
        while (Packs(prefix).Length < packsAtSnapshot + 2)
            await store.WriteChunkAsync(payloads[next++]);

        (await CandidatesAsync(collector, bucket, watermark)).Should().BeEquivalentTo([HashOf(payloads[0])]);
    }

    /// <summary>
    /// With sealing on (the default), seals do not move the numbers up either: a sealed pack is
    /// marked and never adopted again, so its successor takes the lowest free number. The bound
    /// below allows for every seal and is the weaker one; the reuse test above pins the tight one.
    /// </summary>
    [Fact]
    public async Task With_sealing_on_pack_numbers_climb_by_at_most_one_per_seal()
    {
        var (prefix, payloads) = PayloadsInOneBucket(64);
        await using var store = NewStore();
        var collector = store.GarbageCollector;
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var reclaimed = new HashSet<Hash32>();
        var seals = 0;
        var next = 0;

        for (var cycle = 0; cycle < 8; cycle++)
        {
            for (var i = 0; i < 8 && next < payloads.Count; i++, next++)
                await store.WriteChunkAsync(payloads[next]);

            var doomed = (await StoredObjectsAsync(store, bucket)).Where(x => !reclaimed.Contains(x.Hash)).Take(4).ToList();
            var result = await collector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions(), GcCompactionBudget.Unlimited, Ct);
            seals += result.PacksSealed;
            foreach (var hash in result.ReclaimedHashes)
                reclaimed.Add(hash);

            await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        }

        HighestPackNumber().Should().BeLessThan(CountPackFiles() + 4 + seals);
    }

    /// <summary>
    /// A seal must survive the bucket being reopened (an LRU eviction is enough) and a purge in
    /// between. It did not: the successor was numbered lowest-free, below the sealed pack, so a
    /// reopened bucket adopted the sealed pack as its append target again and purge deleted the
    /// empty successor as unreferenced. The garbage was then deferred, and the pack re-sealed, on
    /// every run.
    /// </summary>
    [Fact]
    public async Task A_seal_survives_the_bucket_being_reopened_and_purged()
    {
        var (prefix, payloads) = PayloadsInOneBucket(40);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var options = new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 };
        List<GcObjectRef> doomed;

        await using (var store = NewStore(TinyPackSize))
        {
            // Several packs, then compact the oldest away so a low number is free again.
            var next = 0;
            while (Packs(prefix).Length < 3)
                await store.WriteChunkAsync(payloads[next++]);
            var all = await StoredObjectsAsync(store, bucket);
            await store.GarbageCollector.ReclaimAsync(bucket, all.Where(static o => o.FileNo == 0).ToList(), options, GcCompactionBudget.Unlimited, Ct);
            await store.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);

            // Garbage in the append pack: this pass seals it.
            var last = payloads[next++];
            await store.WriteChunkAsync(last);
            var stored = await StoredObjectsAsync(store, bucket);
            var appendPack = stored.Single(o => o.Hash == HashOf(last)).FileNo;
            doomed = stored.Where(o => o.FileNo == appendPack).ToList();
            doomed.Should().NotBeEmpty();
            var lowestFree = Enumerable.Range(0, 100).First(n => !File.Exists(PackPath(prefix, n)) && !File.Exists(MarkerPath(prefix, n)));

            (await store.GarbageCollector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct)).PacksSealed.Should().Be(1);

            File.Exists(MarkerPath(prefix, appendPack)).Should().BeTrue("the seal is persisted");
            File.Exists(PackPath(prefix, lowestFree)).Should().BeTrue("the successor takes the lowest free number again");
            lowestFree.Should().BeLessThan(appendPack, "the shape that used to hand the sealed pack back on reopen");
        }

        await using (var reopened = NewStore(TinyPackSize))
        {
            await reopened.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
            var result = await reopened.GarbageCollector.ReclaimAsync(bucket, doomed, options, GcCompactionBudget.Unlimited, Ct);

            result.PacksSealed.Should().Be(0, "the sealed pack is no longer the append target");
            result.ReclaimedHashes.Should().BeEquivalentTo(doomed.Select(static d => d.Hash));
        }
    }

    // -----------------------------------------------------------------------
    // The .sealed marker: legacy stores, crashes and stale markers

    private string MarkerPath(string prefix, int no) => Path.Combine(BucketDir(prefix), $"chunks{prefix}-{no}.sealed");

    private static async Task<int> PackOfAsync(ObjectStore store, GcBucketId bucket, byte[] payload)
        => (await StoredObjectsAsync(store, bucket)).Single(o => o.Hash == HashOf(payload)).FileNo;

    [Fact]
    public async Task Packs_that_stop_being_the_append_target_are_marked_sealed_and_never_appended_to_again()
    {
        var (prefix, payloads) = PayloadsInOneBucket(30);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var next = 0;

        await using (var store = NewStore(TinyPackSize))
            while (Packs(prefix).Length < 3)
                await store.WriteChunkAsync(payloads[next++]);

        // Every pack but the append target was full at rollover and carries a marker.
        var markers = Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}-*.sealed").Length;
        markers.Should().Be(Packs(prefix).Length - 1);
        var lengths = Packs(prefix).ToDictionary(static p => p, static p => new FileInfo(p).Length);

        await using (var reopened = NewStore(TinyPackSize))
        {
            await reopened.WriteChunkAsync(payloads[next]);
            var pack = await PackOfAsync(reopened, bucket, payloads[next]);
            File.Exists(MarkerPath(prefix, pack)).Should().BeFalse("writes go to the one unsealed pack");
        }

        foreach (var (pack, length) in lengths.Where(kv => File.Exists(Path.ChangeExtension(kv.Key, ".sealed"))))
            new FileInfo(pack).Length.Should().Be(length, $"{Path.GetFileName(pack)} is sealed");
    }

    /// <summary>
    /// A store written before markers existed has none. It opens, adopts its highest live pack as
    /// before, and a full one is sealed on the first append instead of being appended to.
    /// </summary>
    [Fact]
    public async Task A_store_without_markers_opens_and_works_and_seals_a_full_pack_on_first_append()
    {
        var (prefix, payloads) = PayloadsInOneBucket(30);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var next = 0;

        await using (var store = NewStore(TinyPackSize))
            while (Packs(prefix).Length < 3)
                await store.WriteChunkAsync(payloads[next++]);

        foreach (var marker in Directory.GetFiles(BucketDir(prefix), "*.sealed"))
            File.Delete(marker);

        var highest = Packs(prefix).Select(static p => int.Parse(Path.GetFileNameWithoutExtension(p).Split('-')[^1])).Max();
        var highestLength = new FileInfo(PackPath(prefix, highest)).Length;

        await using (var legacy = NewStore(TinyPackSize))
        {
            for (var i = 0; i < next; i++)
                (await legacy.ReadChunkAsync(HashOf(payloads[i]).ToHexString())).Should().Equal(payloads[i]);

            await legacy.WriteChunkAsync(payloads[next]);
            var landed = await PackOfAsync(legacy, bucket, payloads[next]);

            if (highestLength >= TinyPackSize)
            {
                File.Exists(MarkerPath(prefix, highest)).Should().BeTrue("a full legacy append pack is sealed, as the rollover would have");
                landed.Should().NotBe(highest);
            }
            else
            {
                landed.Should().Be(highest, "a legacy store adopts its highest live pack, as before");
            }
        }
    }

    /// <summary>
    /// A crash after the marker is durable but before the successor exists leaves every pack
    /// sealed. The next append allocates a new append target and leaves the sealed pack alone.
    /// </summary>
    [Fact]
    public async Task A_crash_between_the_marker_and_the_successor_leaves_the_sealed_pack_untouched()
    {
        var (prefix, payloads) = PayloadsInOneBucket(4);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        await using (var store = NewStore(OnePackSize))
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        File.WriteAllText(MarkerPath(prefix, 0), DateTimeOffset.UtcNow.ToString("O"));
        var sealedLength = new FileInfo(PackPath(prefix, 0)).Length;

        await using (var reopened = NewStore(OnePackSize))
        {
            await reopened.WriteChunkAsync(payloads[2]);
            (await PackOfAsync(reopened, bucket, payloads[2])).Should().Be(1);
            new FileInfo(PackPath(prefix, 0)).Length.Should().Be(sealedLength);
            for (var i = 0; i < 3; i++)
                (await reopened.ReadChunkAsync(HashOf(payloads[i]).ToHexString())).Should().Equal(payloads[i]);
        }
    }

    /// <summary>
    /// A crash before the marker became durable leaves only the atomic write's temp file. The
    /// store removes it at open; the pack is unsealed, exactly as if the seal never happened, and
    /// the next collection seals it again.
    /// </summary>
    [Fact]
    public async Task A_crash_before_the_marker_was_durable_leaves_the_pack_unsealed_and_the_next_run_seals_it()
    {
        var (prefix, payloads) = PayloadsInOneBucket(4);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);

        await using (var store = NewStore(OnePackSize))
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        var temp = MarkerPath(prefix, 0) + $".{Guid.NewGuid():N}{BinStash.Infrastructure.Storage.Durability.DurableFile.TempSuffix}";
        File.WriteAllText(temp, "partial");

        await using var reopened = NewStore(OnePackSize);
        File.Exists(temp).Should().BeFalse("orphan temp files are removed when the store opens");
        File.Exists(MarkerPath(prefix, 0)).Should().BeFalse();

        await reopened.WriteChunkAsync(payloads[2]);
        (await PackOfAsync(reopened, bucket, payloads[2])).Should().Be(0, "the unsealed pack is still the append target");

        var doomed = (await StoredObjectsAsync(reopened, bucket)).Where(o => o.Hash == HashOf(payloads[0])).ToList();
        var result = await reopened.GarbageCollector.ReclaimAsync(bucket, doomed, new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);
        result.PacksSealed.Should().Be(1);
        File.Exists(MarkerPath(prefix, 0)).Should().BeTrue();
    }

    /// <summary>
    /// A marker whose pack is gone keeps its number out of the allocator, so a new append target
    /// can never be born looking sealed, until the purge removes the marker.
    /// </summary>
    [Fact]
    public async Task A_stale_marker_keeps_its_number_taken_until_the_purge_removes_it()
    {
        var (prefix, payloads) = PayloadsInOneBucket(40);

        await using (var store = NewStore(TinyPackSize))
            await store.WriteChunkAsync(payloads[0]);

        File.WriteAllText(MarkerPath(prefix, 1), "stale");
        File.WriteAllText(MarkerPath(prefix, 2), "stale");

        await using (var reopened = NewStore(TinyPackSize))
        {
            var next = 1;
            while (Packs(prefix).Length < 3)
                await reopened.WriteChunkAsync(payloads[next++]);

            File.Exists(PackPath(prefix, 1)).Should().BeFalse("number 1 is held by its stale marker");
            File.Exists(PackPath(prefix, 2)).Should().BeFalse("number 2 is held by its stale marker");

            await reopened.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
            File.Exists(MarkerPath(prefix, 1)).Should().BeFalse("the purge removes a marker without a pack");
            File.Exists(MarkerPath(prefix, 2)).Should().BeFalse();

            for (var i = 0; i < next; i++)
                (await reopened.ReadChunkAsync(HashOf(payloads[i]).ToHexString())).Should().Equal(payloads[i]);

            while (!File.Exists(PackPath(prefix, 1)) && next < payloads.Count)
                await reopened.WriteChunkAsync(payloads[next++]);
            File.Exists(PackPath(prefix, 1)).Should().BeTrue("the freed number is reused");
        }
    }

    // -----------------------------------------------------------------------
    // F09: condemned entries are absent for every "already stored?" decision

    [Fact]
    public async Task A_condemned_entry_is_not_deduplicated_against_and_its_fresh_copy_survives_the_reclaim()
    {
        var (prefix, payloads) = PayloadsInOneBucket(6);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(OnePackSize);
        var collector = store.GarbageCollector;
        foreach (var p in payloads) await store.WriteChunkAsync(p);

        var doomedHash = HashOf(payloads[0]);
        await using var reservation = await collector.ReserveForReclaimAsync(bucket, [doomedHash, HashOf(payloads[1])], Ct);
        reservation.Doomed.Should().HaveCount(2);
        reservation.NotIndexed.Should().BeEmpty();

        (await store.ContainsChunkAsync(doomedHash.ToHexString())).Should().BeFalse("a condemned entry is not 'stored'");
        (await store.FindChunksNotStoredAsync([doomedHash, HashOf(payloads[2])], Ct)).Should().Equal(doomedHash);
        (await store.ReadChunkAsync(doomedHash.ToHexString())).Should().Equal(payloads[0], "reads still serve it");

        var (wasNew, _) = await store.WriteChunkAsync(payloads[0]);
        wasNew.Should().BeTrue("a write of a condemned object stores a fresh copy instead of deduplicating");
        (await store.ContainsChunkAsync(doomedHash.ToHexString())).Should().BeTrue("the fresh copy is an ordinary entry");

        // The append pack is sealed by the first pass and compacted by the second.
        var options = new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 };
        await reservation.ReclaimAsync(options, GcCompactionBudget.Unlimited, Ct);
        var result = await reservation.ReclaimAsync(options, GcCompactionBudget.Unlimited, Ct);

        result.ReclaimedHashes.Should().Equal([HashOf(payloads[1])], "the re-uploaded object is not reclaimed, its old copy is just dropped");
        (await store.ReadChunkAsync(doomedHash.ToHexString())).Should().Equal(payloads[0]);
        (await store.ContainsChunkAsync(HashOf(payloads[1]).ToHexString())).Should().BeFalse();
    }

    [Fact]
    public async Task A_reservation_resolves_locations_from_the_live_index_and_lifts_what_it_releases()
    {
        var (prefix, payloads) = PayloadsInOneBucket(3);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(OnePackSize);
        var collector = store.GarbageCollector;
        await store.WriteChunkAsync(payloads[0]);
        var never = HashOf(payloads[2]);

        await using (var reservation = await collector.ReserveForReclaimAsync(bucket, [HashOf(payloads[0]), never], Ct))
        {
            reservation.NotIndexed.Should().Equal(never);
            reservation.Release([HashOf(payloads[0])]);
            reservation.Doomed.Should().BeEmpty();
            (await store.ContainsChunkAsync(HashOf(payloads[0]).ToHexString())).Should().BeTrue("released entries are ordinary again");
        }

        await using (await collector.ReserveForReclaimAsync(bucket, [HashOf(payloads[0])], Ct))
            (await store.ContainsChunkAsync(HashOf(payloads[0]).ToHexString())).Should().BeFalse();

        (await store.ContainsChunkAsync(HashOf(payloads[0]).ToHexString())).Should().BeTrue("disposing lifts the condemnation");
        (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeFalse();
    }

    private int CountPackFiles()
        => Directory.Exists(_root)
            ? Directory.EnumerateFiles(_root, "*.pack", SearchOption.AllDirectories).Count()
            : 0;
}
