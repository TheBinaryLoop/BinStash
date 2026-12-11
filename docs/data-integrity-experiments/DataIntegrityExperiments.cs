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

using System.Reflection;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Storage;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// SCRATCH — data-integrity audit experiments (docs/data-integrity-assessment.md).
///
/// <para>
/// These tests deliberately damage an on-disk store (bit flips, torn tails, deleted or corrupt
/// index files) and RECORD what the read path does. They are observational: each one writes its
/// findings to the test output and asserts the behaviour observed on master at audit time, so a
/// future fix will flip the assertion and flag that the finding is resolved. They are not
/// regression tests in their current shape.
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
    // E1 / E2 — single bit flips inside a pack entry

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
        Assert.StartsWith("InvalidDataException", outcome);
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
    // E3 — torn pack tail (crash / disk-full mid append), then more appends

    [Theory]
    [InlineData("partial-entry")]
    [InlineData("zero-fill")]
    public async Task E3_torn_pack_tail_followed_by_appends_breaks_rebuild_for_the_bucket(string tornKind)
    {
        var (prefix, payloads) = PayloadsInOneBucket(4, payloadSize: 2048);

        await using (var store = NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        // Simulate the process dying after part of payload[2]'s entry hit the pack but before its
        // index-log record was written (the order WriteIndexedDataAsync uses).
        byte[] garbage;
        if (tornKind == "partial-entry")
        {
            var other = Path.Combine(_root, "donor");
            await using (var donor = NewStore(root: other))
                await donor.WriteChunkAsync(payloads[2]);
            var full = await File.ReadAllBytesAsync(Path.Combine(other, "Chunks", prefix[..2], $"chunks{prefix}-0.pack"), Ct);
            garbage = full[..(full.Length / 2)];
            Directory.Delete(other, true);
        }
        else
        {
            // NTFS/ext4 power loss can leave an extended-but-unwritten (zero) region.
            garbage = new byte[4096];
        }

        await using (var fs = new FileStream(PackPath(prefix, 0), FileMode.Append))
            await fs.WriteAsync(garbage, Ct);

        await using (var store = NewStore())
        {
            // Restart: the next append goes after the torn bytes.
            await store.WriteChunkAsync(payloads[3]);
            Log($"E3[{tornKind}] after restart: p0={await TryRead(store, payloads[0])} p1={await TryRead(store, payloads[1])} p3={await TryRead(store, payloads[3])}");
        }

        await using (var store = NewStore())
        {
            var ok = await store.RebuildStorageAsync();
            Log($"E3[{tornKind}] RebuildStorageAsync -> {ok}; failures: {string.Join(" | ", store.RebuildFailures)}");
            Log($"E3[{tornKind}] after failed rebuild: p0={await TryRead(store, payloads[0])} p3={await TryRead(store, payloads[3])}");
            Assert.False(ok);
        }
    }

    // -----------------------------------------------------------------------
    // E4 — torn index-log tail, then more appends, then restart

    [Fact]
    public async Task E4_torn_log_tail_hides_later_entries_after_restart_until_rebuild()
    {
        var (prefix, payloads) = PayloadsInOneBucket(5);

        await using (var store = NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        // Tear the last log record (crash / disk-full during the ~40 byte append).
        var log = LogPath(prefix);
        var len = new FileInfo(log).Length;
        await using (var fs = new FileStream(log, FileMode.Open))
            fs.SetLength(len - 5);

        await using (var store = NewStore())
        {
            Log($"E4 restart#1: p0={await TryRead(store, payloads[0])} p1={await TryRead(store, payloads[1])}");
            await store.WriteChunkAsync(payloads[2]);
            await store.WriteChunkAsync(payloads[3]);
            Log($"E4 restart#1 after new writes: p2={await TryRead(store, payloads[2])} p3={await TryRead(store, payloads[3])}");
        }

        string p2After, p3After;
        await using (var store = NewStore())
        {
            p2After = await TryRead(store, payloads[2]);
            p3After = await TryRead(store, payloads[3]);
            Log($"E4 restart#2: p0={await TryRead(store, payloads[0])} p1={await TryRead(store, payloads[1])} p2={p2After} p3={p3After}");
        }

        await using (var store = NewStore())
        {
            var ok = await store.RebuildStorageAsync();
            Log($"E4 rebuild -> {ok}: p1={await TryRead(store, payloads[1])} p2={await TryRead(store, payloads[2])} p3={await TryRead(store, payloads[3])}");
        }

        Assert.NotEqual("OK", p2After);
    }

    // -----------------------------------------------------------------------
    // E5 — index log deleted

    [Fact]
    public async Task E5_deleted_log_makes_chunks_unreadable_until_rebuild()
    {
        var (prefix, payloads) = PayloadsInOneBucket(3);
        await using (var store = NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        File.Delete(LogPath(prefix));

        string before;
        await using (var store = NewStore())
        {
            before = await TryRead(store, payloads[0]);
            Log($"E5 log deleted -> {before}");
            var ok = await store.RebuildStorageAsync();
            Log($"E5 rebuild -> {ok}; p0={await TryRead(store, payloads[0])} p2={await TryRead(store, payloads[2])}");
            Assert.Equal("OK", await TryRead(store, payloads[2]));
        }

        Assert.StartsWith("KeyNotFoundException", before);
    }

    // -----------------------------------------------------------------------
    // E6 — corrupt segment is skipped silently; purge then deletes live packs

    [Fact]
    public async Task E6_corrupt_segment_plus_purge_permanently_deletes_live_packs()
    {
        var (prefix, payloads) = PayloadsInOneBucket(10);

        await using (var store = NewStore(TinyPackSize))
        {
            for (var i = 0; i < 8; i++) await store.WriteChunkAsync(payloads[i]);
            // Any rebuild or GC compaction publishes the bucket index as one sorted segment.
            Assert.True(await store.RebuildStorageAsync());
            // New ingest afterwards lands in the append log.
            await store.WriteChunkAsync(payloads[8]);
        }

        var packsBefore = Packs(prefix).Length;
        var seg = Assert.Single(Segments(prefix));
        FlipBit(seg, 0); // magic byte -> segment refused at load, silently skipped

        await using (var store = NewStore(TinyPackSize))
        {
            Log($"E6 after segment corruption: p0={await TryRead(store, payloads[0])} p8={await TryRead(store, payloads[8])}");

            // Production calls this with the configured drain window; pack mtime is the clock for
            // unmarked packs, and sealed packs are typically far older than any window.
            var purge = await store.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
            Log($"E6 purge: deleted={purge.PacksDeleted} freed={purge.BytesFreed} draining={purge.PacksStillDraining}; packs {packsBefore} -> {Packs(prefix).Length}");

            var ok = await store.RebuildStorageAsync();
            var survivors = 0;
            for (var i = 0; i < 9; i++)
                if (await TryRead(store, payloads[i]) == "OK") survivors++;
            Log($"E6 rebuild after purge -> {ok}; readable chunks {survivors}/9");

            Assert.True(purge.PacksDeleted > 0);
            Assert.True(survivors < 9);
        }
    }

    [Fact]
    public async Task E6b_corrupt_only_segment_with_empty_log_is_protected_by_index_usable_guard()
    {
        var (prefix, payloads) = PayloadsInOneBucket(8);
        await using (var store = NewStore(TinyPackSize))
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            Assert.True(await store.RebuildStorageAsync());
        }

        FlipBit(Assert.Single(Segments(prefix)), 0);
        var packsBefore = Packs(prefix).Length;

        await using var reopened = NewStore(TinyPackSize);
        var purge = await reopened.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        Log($"E6b purge with fully-empty index: deleted={purge.PacksDeleted}; packs {packsBefore} -> {Packs(prefix).Length}");
        Assert.Equal(0, purge.PacksDeleted);
    }

    // -----------------------------------------------------------------------
    // E7 — index entry pointing at another valid entry serves wrong bytes silently

    [Fact]
    public async Task E7_misdirected_index_entry_serves_wrong_bytes_without_error()
    {
        var (prefix, payloads) = PayloadsInOneBucket(2);
        await using (var store = NewStore())
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            Assert.True(await store.RebuildStorageAsync());
        }

        // Segment layout: 8 byte header, then 48-byte records [hash32][fileNo u32][offset u64][len u32].
        // Swap the location fields of the two records (models a corrupted offset that happens to land
        // on another entry's boundary, or a buggy relocation during compaction).
        var seg = Assert.Single(Segments(prefix));
        var bytes = await File.ReadAllBytesAsync(seg, Ct);
        var a = bytes.AsSpan(8 + 32, 16).ToArray();
        var b = bytes.AsSpan(8 + 48 + 32, 16).ToArray();
        a.CopyTo(bytes, 8 + 48 + 32);
        b.CopyTo(bytes, 8 + 32);
        await File.WriteAllBytesAsync(seg, bytes, Ct);

        await using var reopened = NewStore();
        var o0 = await TryRead(reopened, payloads[0]);
        var o1 = await TryRead(reopened, payloads[1]);
        Log($"E7 swapped locations: p0={o0} p1={o1}");
        Assert.StartsWith("WRONG-BYTES", o0);
    }

    // -----------------------------------------------------------------------
    // E8 — release definition (.rdef) bit flips

    [Fact]
    public async Task E8_rdef_bit_flips_are_not_detected_by_the_store_and_partly_not_by_the_parser()
    {
        var package = ManyArtifacts(300);
        var (original, _) = await ReleasePackageSerializer.SerializeAsync(package);

        await using (var store = NewStore())
        {
            await store.WriteReleasePackageAsync(original);
            var hash = new Hash32(Blake3.Hasher.Hash(original).AsSpan()).ToHexString();
            var path = Path.Combine(_root, "Releases", hash[..3], hash + ".rdef");
            FlipBit(path, original.Length / 2, 3);
            var readBack = await store.ReadReleasePackageAsync(hash);
            Log($"E8 ReadReleasePackageAsync after flip: returned {readBack.Length} bytes, identical={readBack.AsSpan().SequenceEqual(original)} (no verification against the content-addressed name)");
            Assert.False(readBack.AsSpan().SequenceEqual(original));
        }

        int threw = 0, silentlyDifferent = 0, identical = 0;
        var step = Math.Max(1, original.Length / 400);
        for (var pos = 0; pos < original.Length; pos += step)
        {
            var mutated = (byte[])original.Clone();
            mutated[pos] ^= 0x10;
            try
            {
                var (pkg, _) = await ReleasePackageSerializer.DeserializeAsync(mutated, Ct);
                var (re, _) = await ReleasePackageSerializer.SerializeAsync(pkg);
                if (re.AsSpan().SequenceEqual(original)) identical++;
                else silentlyDifferent++;
            }
            catch
            {
                threw++;
            }
        }

        Log($"E8 rdef size={original.Length}B, single-bit flips at {(original.Length + step - 1) / step} positions: threw={threw}, parsed-but-different={silentlyDifferent}, parsed-identical={identical}");

        // Truncation
        var truncated = original[..(original.Length - 7)];
        string truncOutcome;
        try { await ReleasePackageSerializer.DeserializeAsync(truncated, Ct); truncOutcome = "parsed"; }
        catch (Exception ex) { truncOutcome = ex.GetType().Name; }
        Log($"E8 truncated rdef (-7 bytes) -> {truncOutcome}");
    }

    private static ReleasePackage ManyArtifacts(int count)
    {
        var artifacts = new List<OutputArtifact>(count);
        for (var i = 0; i < count; i++)
        {
            var h = Blake3.Hasher.Hash(BitConverter.GetBytes(i));
            artifacts.Add(new OutputArtifact
            {
                Path = $"comp{i % 7}/dir{i % 13}/file-{i:D4}.bin",
                ComponentName = $"comp{i % 7}",
                Kind = OutputArtifactKind.File,
                RequiresBytePerfectReconstruction = false,
                Backing = new OpaqueBlobBacking { ContentHash = new Hash32(h.AsSpan()), Length = 1024 + i * 17 }
            });
        }

        return new ReleasePackage
        {
            Version = "1.2.3",
            ReleaseId = "rel",
            RepoId = "repo",
            Notes = "audit",
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            OutputArtifacts = artifacts
        };
    }

    // -----------------------------------------------------------------------
    // E10 — watermark vs lowest-free pack numbering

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

    // -----------------------------------------------------------------------
    // E11 — can a rotted chunk be repaired by re-uploading it?

    [Fact]
    public async Task E11_reupload_does_not_repair_a_rotted_chunk_and_rebuild_fails_the_bucket()
    {
        var (prefix, payloads) = PayloadsInOneBucket(3, payloadSize: 4096);
        await using (var store = NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        FlipBit(PackPath(prefix, 0), 21 + 10); // inside payload[0]'s body

        await using var reopened = NewStore();
        var (wasNew, _) = await reopened.WriteChunkAsync(payloads[0]);
        var afterReupload = await TryRead(reopened, payloads[0]);
        Log($"E11 re-upload WasNew={wasNew}; read after re-upload: {afterReupload}");

        var ok = await reopened.RebuildStorageAsync();
        Log($"E11 rebuild -> {ok}; failures: {string.Join(" | ", reopened.RebuildFailures)}; healthy sibling p1={await TryRead(reopened, payloads[1])}");

        Assert.False(wasNew);
        Assert.NotEqual("OK", afterReupload);
    }

    // -----------------------------------------------------------------------
    // E12 — a TRANSIENT open failure on a segment (AV scanner / backup agent) + purge

    [Fact]
    public async Task E12_transient_segment_open_failure_hides_chunks_for_the_handler_lifetime()
    {
        var (prefix, payloads) = PayloadsInOneBucket(10);
        await using (var store = NewStore(TinyPackSize))
        {
            for (var i = 0; i < 8; i++) await store.WriteChunkAsync(payloads[i]);
            Assert.True(await store.RebuildStorageAsync());
            await store.WriteChunkAsync(payloads[8]);
        }

        var seg = Assert.Single(Segments(prefix));
        await using var store2 = NewStore(TinyPackSize);
        // The earlier store instance still maps the segment (deferred disposal), so an exclusive
        // open is impossible here; model the transient failure as the file being briefly
        // unavailable while the bucket's index is first loaded, then reappearing.
        File.Move(seg, seg + ".hold");
        var during = await TryRead(store2, payloads[8]);
        File.Move(seg + ".hold", seg);

        var p0 = await TryRead(store2, payloads[0]);
        var packsBefore = Packs(prefix).Length;
        var purge = await store2.GarbageCollector.PurgeObsoletePacksAsync(TimeSpan.Zero, Ct);
        Log($"E12 p8 during lock={during}; p0 after lock released={p0}; purge deleted={purge.PacksDeleted} draining={purge.PacksStillDraining}; packs {packsBefore} -> {Packs(prefix).Length}: {string.Join(",", Packs(prefix).Select(p => $"{Path.GetFileName(p)}@{File.GetLastWriteTimeUtc(p):HH:mm:ss.fff}"))} now={DateTime.UtcNow:HH:mm:ss.fff}");
        Log($"E12 p0 read after purge: {await TryRead(store2, payloads[0])}");
        string deleteProbe;
        try { File.Delete(PackPath(prefix, 0)); deleteProbe = File.Exists(PackPath(prefix, 0)) ? "still exists" : "deleted by probe"; }
        catch (Exception ex) { deleteProbe = $"{ex.GetType().Name}: {ex.Message}"; }
        Log($"E12 direct delete probe of pack 0: {deleteProbe}");
        // Observed: the chunk stays invisible after the file is back (the handler keeps its first
        // view), but this purge ran on a re-created handler that re-loaded the segment, so nothing
        // was deleted. The purge half of this scenario is therefore NOT reproduced.
        Assert.StartsWith("KeyNotFoundException", p0);
    }

    // -----------------------------------------------------------------------
    // E13 — torn pack tail AND lost log: bytes intact, but no tool can re-index them

    [Fact]
    public async Task E13_torn_tail_plus_lost_log_leaves_intact_bytes_unrecoverable()
    {
        var (prefix, payloads) = PayloadsInOneBucket(3, payloadSize: 2048);
        await using (var store = NewStore())
            await store.WriteChunkAsync(payloads[0]);

        await using (var fs = new FileStream(PackPath(prefix, 0), FileMode.Append))
            await fs.WriteAsync(new byte[100], Ct); // torn/zeroed tail

        await using (var store = NewStore())
            await store.WriteChunkAsync(payloads[1]); // appended after the torn region

        File.Delete(LogPath(prefix));

        await using var reopened = NewStore();
        var ok = await reopened.RebuildStorageAsync();
        var p0 = await TryRead(reopened, payloads[0]);
        var p1 = await TryRead(reopened, payloads[1]);
        Log($"E13 rebuild -> {ok}; p0={p0}; p1={p1}");
        Assert.False(ok);
    }

    // -----------------------------------------------------------------------
    // E9 — RebuildPackFilesAsync re-acquires the non-reentrant write lock

    [Fact]
    public async Task E9_RebuildPackFilesAsync_deadlocks_on_its_own_write_lock()
    {
        var (prefix, payloads) = PayloadsInOneBucket(2);
        await using (var writer = NewStore())
            foreach (var p in payloads) await writer.WriteChunkAsync(p);

        // Fresh process: no append stream open yet (on Windows an open append stream makes the
        // in-place pack rewrite fail with a sharing violation before the lock issue is reached).
        var store = NewStore(); // deliberately not disposed: the handler ends up wedged

        var acquire = typeof(ObjectStore).GetMethod("AcquireGcHandlerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var vt = acquire.Invoke(store, [new GcBucketId(GcObjectCategory.Chunk, prefix), CancellationToken.None])!;
        var asTask = (Task)vt.GetType().GetMethod("AsTask")!.Invoke(vt, null)!;
        await asTask;
        var lease = asTask.GetType().GetProperty("Result")!.GetValue(asTask)!;
        var handler = lease.GetType().GetProperty("Handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lease)!;
        var rebuild = handler.GetType().GetMethod("RebuildPackFilesAsync", Type.EmptyTypes)!;

        var run = (Task)rebuild.Invoke(handler, null)!;
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), Ct)) == run;
        Log($"E9 RebuildPackFilesAsync completed within 10s: {finished}; status={run.Status}; error={run.Exception?.InnerException?.GetType().Name}: {run.Exception?.InnerException?.Message}");
        Assert.False(finished);
        // The handler is now wedged (write lock held forever); don't dispose the lease/store cleanly.
    }
}
