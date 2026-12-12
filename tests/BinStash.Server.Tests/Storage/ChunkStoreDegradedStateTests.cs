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

using BinStash.Core.Entities;
using BinStash.Core.Storage.Gc;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// A bucket whose index could not be loaded completely is flagged degraded, keeps serving what
/// it can, and refuses every operation that deletes data on the strength of "unreferenced"
/// until a rebuild succeeds (audit F05/F06, experiments E6, E12).
/// </summary>
public sealed class ChunkStoreDegradedStateTests : IDisposable
{
    private const long TinyPackSize = 512;

    private readonly StoreFixture _fx = new("binstash-degraded");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Eight chunks indexed by one segment (after a rebuild), a ninth in the log.</summary>
    private async Task<(string Prefix, List<byte[]> Payloads)> SegmentPlusLogBucketAsync()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(10);
        await using var store = _fx.NewStore(TinyPackSize);
        for (var i = 0; i < 8; i++) await store.WriteChunkAsync(payloads[i]);
        (await store.RebuildStorageAsync()).Should().BeTrue();
        await store.WriteChunkAsync(payloads[8]);
        return (prefix, payloads);
    }

    [Fact]
    public async Task E6_corrupt_segment_degrades_the_bucket_and_purge_and_compaction_are_refused_until_rebuild()
    {
        var (prefix, payloads) = await SegmentPlusLogBucketAsync();
        var packsBefore = _fx.Packs(prefix).Length;
        StoreFixture.FlipBit(Assert.Single(_fx.Segments(prefix)), 0); // magic byte

        await using var store = _fx.NewStore(TinyPackSize);
        (await _fx.TryRead(store, payloads[8])).Should().Be("OK", "reads still serve what the loaded index resolves");
        (await _fx.TryRead(store, payloads[0])).Should().StartWith("IncompleteIndexException",
            "the chunk may be in the segment that did not load, so the miss must not read as a loss");
        (await store.FindChunksNotStoredAsync([StoreFixture.HashOf(payloads[0])], Ct)).Should().BeEmpty(
            "an index-only check must not report a loss it cannot see");
        store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}")
            .WhoseValue.Should().Contain("could not be loaded");

        var purge = await store.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        purge.PacksDeleted.Should().Be(0);
        purge.RefusedBuckets.Should().Equal($"chunks/{prefix}");
        _fx.Packs(prefix).Length.Should().Be(packsBefore, "E6 lost 6 of 9 chunks here");

        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var watermark = await store.GarbageCollector.SnapshotWatermarkAsync(bucket, Ct);
        var refs = new List<GcObjectRef>();
        await foreach (var r in store.GarbageCollector.EnumerateBucketAsync(bucket, watermark, Ct))
            refs.Add(r);
        var reclaim = await store.GarbageCollector.ReclaimAsync(bucket, refs,
            new GarbageCollectionOptions { MinimumPackGarbageRatio = 0 }, GcCompactionBudget.Unlimited, Ct);
        reclaim.ReclaimedHashes.Should().BeEmpty();
        reclaim.Warnings.Should().ContainSingle().Which.Should().Contain("degraded");
        _fx.Packs(prefix).Length.Should().Be(packsBefore);

        (await store.RebuildStorageAsync()).Should().BeTrue();
        store.Integrity.DegradedBuckets.Should().BeEmpty();
        for (var i = 0; i < 9; i++)
            (await _fx.TryRead(store, payloads[i])).Should().Be("OK", $"chunk {i} survives");

        // After the rebuild the index is whole again and purge is allowed — and finds nothing live to delete.
        var after = await store.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        after.BucketsRefused.Should().Be(0);
        for (var i = 0; i < 9; i++)
            (await _fx.TryRead(store, payloads[i])).Should().Be("OK");
    }

    [Fact]
    public async Task E6b_corrupt_only_segment_with_empty_log_deletes_nothing()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(8);
        await using (var store = _fx.NewStore(TinyPackSize))
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            (await store.RebuildStorageAsync()).Should().BeTrue();
        }

        StoreFixture.FlipBit(Assert.Single(_fx.Segments(prefix)), 0);
        var packsBefore = _fx.Packs(prefix).Length;

        await using var reopened = _fx.NewStore(TinyPackSize);
        var purge = await reopened.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        purge.PacksDeleted.Should().Be(0);
        _fx.Packs(prefix).Length.Should().Be(packsBefore);
    }

    [Fact]
    public async Task E12_segment_unavailable_at_open_is_picked_up_on_a_read_miss_and_keeps_the_bucket_degraded()
    {
        var (prefix, payloads) = await SegmentPlusLogBucketAsync();
        var seg = Assert.Single(_fx.Segments(prefix));

        await using var store = _fx.NewStore(TinyPackSize);
        File.Move(seg, seg + ".hold");
        (await _fx.TryRead(store, payloads[8])).Should().Be("OK"); // the bucket loads without its segment
        File.Move(seg + ".hold", seg);

        (await _fx.TryRead(store, payloads[0])).Should().Be("OK", "the handler no longer keeps its first, incomplete view");
        store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}");

        var packsBefore = _fx.Packs(prefix).Length;
        var purge = await store.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        purge.PacksDeleted.Should().Be(0);
        _fx.Packs(prefix).Length.Should().Be(packsBefore);

        for (var i = 0; i < 9; i++)
            (await _fx.TryRead(store, payloads[i])).Should().Be("OK");
    }

    [Fact]
    public async Task Transient_sharing_violation_on_a_segment_is_reported_then_healed_by_a_read_miss()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "exclusive opens are only enforced on Windows");

        var (prefix, payloads) = await SegmentPlusLogBucketAsync();

        // A copy, because the store that wrote the segment keeps it mapped for a grace period.
        var copy = Path.Combine(_fx.Root, "copy");
        CopyDirectory(Path.Combine(_fx.Root, "Chunks"), Path.Combine(copy, "Chunks"));
        var seg = Directory.GetFiles(Path.Combine(copy, "Chunks", prefix[..2]), $"chunks{prefix}.seg-*.idx").Single();

        await using var store = _fx.NewStore(TinyPackSize, root: copy);
        string during;
        using (new FileStream(seg, FileMode.Open, FileAccess.Read, FileShare.None)) // antivirus / backup agent
        {
            during = await _fx.TryRead(store, payloads[8]);
        }

        during.Should().Be("OK");
        store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}")
            .WhoseValue.Should().Contain("IOException");

        string missDuringLock;
        IReadOnlyList<BinStash.Contracts.Hashing.Hash32> notStoredDuringLock;
        using (new FileStream(seg, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            missDuringLock = await _fx.TryRead(store, payloads[0]);
            notStoredDuringLock = await store.FindChunksNotStoredAsync([StoreFixture.HashOf(payloads[0])], Ct);
        }

        missDuringLock.Should().StartWith("IncompleteIndexException", "a sharing violation is not a lost chunk");
        notStoredDuringLock.Should().BeEmpty("nothing may drop a catalogue row on a transient lock");

        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct); // read misses re-check the segment files at most once a second

        (await _fx.TryRead(store, payloads[0])).Should().Be("OK", "the lock is gone, the miss reloads the segment");
        store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}", "only a rebuild proves the index whole");
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to, StringComparison.Ordinal));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to, StringComparison.Ordinal));
    }
}
