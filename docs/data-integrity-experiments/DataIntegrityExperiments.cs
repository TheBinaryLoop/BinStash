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

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// SCRATCH — data-integrity audit experiments (docs/data-integrity-assessment.md, §3).
///
/// <para>
/// These tests deliberately damage an on-disk store and RECORD what the store does. They are
/// observational and not compiled with the test project (copy the file to
/// tests/BinStash.Server.Tests/Storage/ to run it).
/// </para>
/// <para>
/// Status as of 2026-12-11. The experiments whose asserted (buggy) behaviour no longer holds have
/// been removed from this file because each is now covered by a real regression test in
/// tests/BinStash.Server.Tests that asserts the fixed behaviour:
/// <list type="bullet">
///   <item>E3 → ChunkStoreCrashRecoveryTests.E3_torn_pack_tail_is_cut_before_the_next_append_and_the_bucket_stays_rebuildable</item>
///   <item>E4 → ChunkStoreCrashRecoveryTests.E4_torn_log_tail_is_cut_before_the_next_append_so_later_entries_survive_restarts</item>
///   <item>E5 → ChunkStoreCrashRecoveryTests.Valid_entry_appended_but_never_logged_is_reindexed_and_never_truncated (a lost log no longer hides the append pack's chunks: they are re-indexed when the bucket opens), ChunkStoreRebuildTests.Rebuild_from_packs_alone_recovers_every_intact_entry_around_garbage_and_a_bad_length (sealed packs: a rebuild)</item>
///   <item>E6/E6b → ChunkStoreDegradedStateTests.E6_corrupt_segment_degrades_the_bucket_and_purge_and_compaction_are_refused_until_rebuild, .E6b_corrupt_only_segment_with_empty_log_deletes_nothing</item>
///   <item>E7 → ObjectStoreContentVerificationTests.E7_swapped_index_entries_are_detected_instead_of_serving_the_other_chunk, ChunkStoreVerifyTests.E7_misdirected_index_entries_are_reported_with_their_hashes, RepairByUploadTests.Reupload_repairs_an_index_entry_that_points_at_another_chunk</item>
///   <item>E8 → ReleaseDefinitionIntegrityTests.E8_every_single_bit_flip_in_a_stored_definition_is_refused_on_read</item>
///   <item>E9 → PackRewriteTests.E9_pack_rewrite_on_a_freshly_opened_bucket_completes</item>
///   <item>E11 → ChunkStoreRebuildTests.E11_rebuild_skips_a_rotted_entry_keeps_its_siblings_and_lets_a_reupload_repair_it, RepairByUploadTests.E11_reupload_of_a_rotted_chunk_stores_a_fresh_copy_that_survives_restart_and_rebuild</item>
///   <item>E12 → ChunkStoreDegradedStateTests.E12_segment_unavailable_at_open_is_picked_up_on_a_read_miss_and_keeps_the_bucket_degraded, .Transient_sharing_violation_on_a_segment_is_reported_then_healed_by_a_read_miss</item>
///   <item>E13 → ChunkStoreCrashRecoveryTests.E13_torn_tail_then_append_then_lost_log_is_fully_recoverable</item>
/// </list>
/// What remains: E1 and E2 record behaviour that is correct and still holds — damage is detected,
/// never served (re-run 2026-12-11: E1 and four of the five E2 header flips now surface as
/// KeyNotFoundException, because opening the bucket drops the damaged newest entry's log record;
/// see the E1 remarks). E10 and E10b still reproduce F08 (the GC watermark), which is open; GC
/// stays off by default.
/// </para>
/// </summary>
[Trait("Category", "DataIntegrityAudit")]
public sealed class DataIntegrityExperiments : IDisposable
{
    private const long TinyPackSize = 512;
    private const long OnePackSize = 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-integrity-audit", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    private ObjectStore NewStore(long maxPackSize = OnePackSize, string? root = null)
        => new(root ?? _root, maxOpenHandlers: 32, maxPackSize: maxPackSize);

    private static Hash32 HashOf(byte[] payload) => new(Blake3.Hasher.Hash(payload).AsSpan());

    private static (string Prefix, List<byte[]> Payloads) PayloadsInOneBucket(int count, int payloadSize = 64, int seed = 0)
    {
        var byPrefix = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        for (var i = seed; i < seed + 2_000_000; i++)
        {
            var payload = new byte[payloadSize];
            BitConverter.TryWriteBytes(payload, i);
            for (var j = 4; j < payloadSize; j++)
                payload[j] = (byte)((i * 31 + j * 7) & 0xFF);

            var prefix = HashOf(payload).ToHexString()[..3];
            if (!byPrefix.TryGetValue(prefix, out var list))
                byPrefix[prefix] = list = [];
            list.Add(payload);
            if (list.Count == count)
                return (prefix, list);
        }

        throw new InvalidOperationException("no bucket");
    }

    private string BucketDir(string prefix) => Path.Combine(_root, "Chunks", prefix[..2]);
    private string PackPath(string prefix, int no) => Path.Combine(BucketDir(prefix), $"chunks{prefix}-{no}.pack");
    private string LogPath(string prefix) => Path.Combine(BucketDir(prefix), $"chunks{prefix}.log");
    private string[] Segments(string prefix) => Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}.seg-*.idx");
    private string[] Packs(string prefix) => !Directory.Exists(BucketDir(prefix)) ? [] : Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}-*.pack");

    private static async Task<string> TryRead(ObjectStore store, byte[] payload)
    {
        try
        {
            var data = await store.ReadChunkAsync(HashOf(payload).ToHexString());
            return data.AsSpan().SequenceEqual(payload) ? "OK" : $"WRONG-BYTES(len={data.Length})";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static void FlipBit(string path, long offset, int bit = 0)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        fs.Position = offset;
        var b = fs.ReadByte();
        fs.Position = offset;
        fs.WriteByte((byte)(b ^ (1 << bit)));
    }

    // -----------------------------------------------------------------------
    // E1 / E2 — single bit flips inside a pack entry (still hold: detected, never served)

    /// <remarks>
    /// Since edc5d3c the damaged entry here is the newest one in its pack, so opening the bucket
    /// drops its index-log record as crash damage and the read reports the chunk as not indexed
    /// (KeyNotFoundException) instead of a checksum mismatch. An older entry with the same flip
    /// still reads as InvalidDataException. Either way the bytes are never served.
    /// </remarks>
    [Fact]
    public async Task E1_bit_flip_in_pack_body_is_detected_on_read()
    {
        var (prefix, payloads) = PayloadsInOneBucket(1, payloadSize: 4096);
        await using (var store = NewStore())
            await store.WriteChunkAsync(payloads[0]);

        FlipBit(PackPath(prefix, 0), 21 + 10);

        await using var reopened = NewStore();
        var outcome = await TryRead(reopened, payloads[0]);
        Log($"E1 body flip -> {outcome}");
        Assert.True(outcome.StartsWith("InvalidDataException") || outcome.StartsWith("KeyNotFoundException"), outcome);
    }

    [Fact]
    public async Task E2_bit_flip_in_pack_header_fields()
    {
        var results = new List<string>();
        foreach (var headerOffset in new[] { 0, 4, 5, 9, 13 })
        {
            var root = Path.Combine(_root, $"h{headerOffset}");
            var (prefix, payloads) = PayloadsInOneBucket(1, payloadSize: 4096);
            await using (var store = NewStore(root: root))
                await store.WriteChunkAsync(payloads[0]);

            FlipBit(Path.Combine(root, "Chunks", prefix[..2], $"chunks{prefix}-0.pack"), headerOffset, bit: 1);

            await using var reopened = NewStore(root: root);
            var outcome = await TryRead(reopened, payloads[0]);
            results.Add($"header byte {headerOffset}: {outcome}");
        }

        foreach (var r in results) Log("E2 " + r);
        Assert.DoesNotContain(results, r => r.EndsWith(": OK") || r.Contains("WRONG-BYTES"));
    }

    // -----------------------------------------------------------------------
    // E10 / E10b — GC watermark vs lowest-free pack numbering (F08, still open)

    [Fact]
    public async Task E10_write_after_watermark_is_a_gc_candidate_once_a_low_pack_number_was_reused()
    {
        var (prefix, payloads) = PayloadsInOneBucket(60);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        await using var store = NewStore(TinyPackSize);
        var collector = store.GarbageCollector;

        var next = 0;
        while (Packs(prefix).Length < 3)
            await store.WriteChunkAsync(payloads[next++]);

        // Collect everything in pack 0 and purge it, freeing the number 0.
        var wm0 = await collector.SnapshotWatermarkAsync(bucket, Ct);
        var inPack0 = new List<GcObjectRef>();
        await foreach (var e in collector.EnumerateBucketAsync(bucket, wm0, Ct))
            if (e.FileNo == 0) inPack0.Add(e);
        await collector.ReclaimAsync(bucket, inPack0,
            new GarbageCollectionOptions { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 },
            GcCompactionBudget.Unlimited, Ct);
        await collector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        Log($"E10 packs after purge: {string.Join(",", Packs(prefix).Select(Path.GetFileName))}");

        // Keep ingesting until the append pack rolls over onto the freed low number.
        while (!File.Exists(PackPath(prefix, 0)) && next < payloads.Count - 1)
            await store.WriteChunkAsync(payloads[next++]);
        Log($"E10 packs after rollover: {string.Join(",", Packs(prefix).Select(Path.GetFileName))}");

        // A GC run starts now...
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        // ...and an ingest lands during the run.
        var late = payloads[next];
        await store.WriteChunkAsync(late);

        var candidates = new List<Hash32>();
        await foreach (var e in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            candidates.Add(e.Hash);

        var exposed = candidates.Contains(HashOf(late));
        Log($"E10 watermark={watermark}; chunk written AFTER the watermark is a sweep candidate: {exposed}");
        Assert.True(exposed);
    }

    [Fact]
    public async Task E10b_one_seal_then_one_compaction_is_enough_to_break_the_watermark()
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

        // GC run 1: pack 0 is the append target -> it gets sealed, appends move to a new pack.
        await collector.ReclaimAsync(bucket, await DoomHalfOfPack0(), options, GcCompactionBudget.Unlimited, Ct);
        await store.WriteChunkAsync(payloads[8]);
        // GC run 2: pack 0 is now sealed -> compacted into a freshly allocated (higher) number.
        await collector.ReclaimAsync(bucket, await DoomHalfOfPack0(), options, GcCompactionBudget.Unlimited, Ct);
        Log($"E10b packs: {string.Join(",", Packs(prefix).Select(Path.GetFileName))}; retired markers: {Directory.GetFiles(BucketDir(prefix), "*.retired").Length}");

        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        await store.WriteChunkAsync(payloads[9]);
        var exposed = false;
        await foreach (var e in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            exposed |= e.Hash == HashOf(payloads[9]);

        Log($"E10b watermark={watermark}; write after watermark is a candidate: {exposed}");
        Assert.True(exposed);
    }

}
