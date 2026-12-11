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

using System.Diagnostics;
using BinStash.Contracts.Hashing;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Indexing;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// A re-upload of an object whose stored copy is unusable stores a fresh copy and repoints the
/// index to it (F14 in docs/data-integrity-assessment.md; experiment E11 showed the old behaviour:
/// the upload was deduplicated against the dead entry and repaired nothing). An intact entry is
/// never replaced, and the repaired entry must stay the one that resolves through every tier of the
/// index: the log, its replay after a restart, log flushes, segment compaction and rebuild.
/// </summary>
public sealed class RepairByUploadTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-repair-by-upload");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hash32 HashOf(byte[] payload) => StoreFixture.HashOf(payload);

    private static Hash32 RandomHash()
    {
        var bytes = new byte[32];
        Random.Shared.NextBytes(bytes);
        return new Hash32(bytes);
    }

    [Fact]
    public async Task E11_reupload_of_a_rotted_chunk_stores_a_fresh_copy_that_survives_restart_and_rebuild()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 4096);
        await using (var store = _fx.NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.FlipBit(_fx.PackPath(prefix, 0), 21 + 10); // inside payload[0]'s body
        var packBefore = new FileInfo(_fx.PackPath(prefix, 0)).Length;

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().StartWith("InvalidDataException");

            var (wasNew, _) = await store.WriteChunkAsync(payloads[0]);
            wasNew.Should().BeTrue("the stored copy is corrupt, so the upload must be stored, not deduplicated");
            new FileInfo(_fx.PackPath(prefix, 0)).Length.Should().BeGreaterThan(packBefore);

            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");
            store.Integrity.RecentRepairs.Should().Contain(r => r.Contains(HashOf(payloads[0]).ToHexString()) && r.Contains("checksum mismatch"));
        }

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK", "the log replay must resolve the hash to its newest record");
            (await store.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", store.RebuildFailures));
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK", "the rebuild skips the rotted copy and indexes the fresh one");
            (await _fx.TryRead(store, payloads[2])).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Reupload_of_an_intact_chunk_is_deduplicated_and_writes_nothing()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(1);
        await using var store = _fx.NewStore();
        (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeTrue();
        var packLength = new FileInfo(_fx.PackPath(prefix, 0)).Length;
        var logLength = new FileInfo(_fx.LogPath(prefix)).Length;

        (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeFalse();

        new FileInfo(_fx.PackPath(prefix, 0)).Length.Should().Be(packLength);
        new FileInfo(_fx.LogPath(prefix)).Length.Should().Be(logLength);
        store.Integrity.RepairCount.Should().Be(0);
    }

    [Fact]
    public async Task Reupload_repairs_an_index_entry_that_points_at_another_chunk()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(2);
        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            (await store.RebuildStorageAsync()).Should().BeTrue();
        }

        // E7: swap the location fields of the two segment records.
        var seg = _fx.Segments(prefix).Should().ContainSingle().Subject;
        var bytes = await File.ReadAllBytesAsync(seg, Ct);
        var a = bytes.AsSpan(8 + 32, 16).ToArray();
        var b = bytes.AsSpan(8 + 48 + 32, 16).ToArray();
        a.CopyTo(bytes, 8 + 48 + 32);
        b.CopyTo(bytes, 8 + 32);
        await File.WriteAllBytesAsync(seg, bytes, Ct);

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().StartWith("ContentIntegrityException");
            (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeTrue();
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[1])).Should().StartWith("ContentIntegrityException", "only the uploaded chunk is repaired");
        }

        await using (var store = _fx.NewStore())
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK", "a log record shadows the segment after a restart too");
    }

    /// <summary>
    /// The superseded record is in the log and points past the end of its pack. Replaying a log stops
    /// at the first record that lies beyond its pack, so appending the repair behind it would have lost
    /// the repair — and everything written after it — on the next restart.
    /// </summary>
    [Fact]
    public async Task Repair_of_a_chunk_whose_pack_lost_its_bytes_survives_restart_with_everything_written_after_it()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(4, payloadSize: 2048);

        // A pack size small enough that every entry rolls over into a pack of its own.
        const long tinyPacks = 64;
        await using (var store = _fx.NewStore(maxPackSize: tinyPacks))
        {
            await store.WriteChunkAsync(payloads[0]); // pack 0
            await store.WriteChunkAsync(payloads[1]); // pack 1 (pack 0 is sealed)

            // The bytes of pack 0 are lost but its number stays taken (pack numbers are handed out
            // lowest-free, so a deleted pack 0 would be reused by the repair at the very same
            // offset and make the stale record valid again by accident).
            StoreFixture.SetLength(_fx.PackPath(prefix, 0), 10);
            (await _fx.TryRead(store, payloads[0])).Should().NotBe("OK");

            (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeTrue("the indexed entry's bytes are gone");
            File.Exists(_fx.PackPath(prefix, 2)).Should().BeTrue("the repair went to a new pack, so the stale record stays stale");
            await store.WriteChunkAsync(payloads[2]);
            await store.WriteChunkAsync(payloads[3]);
        }

        await using (var store = _fx.NewStore(maxPackSize: tinyPacks))
        {
            foreach (var p in payloads)
                (await _fx.TryRead(store, p)).Should().Be("OK");

            store.Integrity.DegradedBuckets.Should().BeEmpty("nothing in the log may point past the end of pack 0 any more");
        }
    }

    [Fact]
    public async Task Repair_after_a_crash_between_pack_append_and_log_record_is_redone_by_the_next_upload()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(2, payloadSize: 1024);
        await using (var store = _fx.NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.FlipBit(_fx.PackPath(prefix, 0), 21 + 10);

        // What a crash right after the repair's pack append leaves: the fresh copy is in the pack,
        // the log still names the rotted one.
        StoreFixture.AppendBytes(_fx.PackPath(prefix, 0), await _fx.DonorEntryAsync(payloads[0]));

        await using var reopened = _fx.NewStore();
        (await _fx.TryRead(reopened, payloads[0])).Should().StartWith("InvalidDataException",
            "tail validation does not re-index an entry whose hash the index already resolves");

        (await reopened.WriteChunkAsync(payloads[0])).WasNew.Should().BeTrue();
        (await _fx.TryRead(reopened, payloads[0])).Should().Be("OK");
        (await _fx.TryRead(reopened, payloads[1])).Should().Be("OK");
    }

    /// <summary>
    /// The newest entry for a hash must win across segment levels. A compaction folds the oldest
    /// level-0 segments into a level-1 segment; the level-0 segment a later flush writes is newer
    /// than all of it. Both used to come out the other way round: loading ordered segments by file
    /// name (<c>seg-1NN</c> before <c>seg-0NN</c>) and compaction put its output in front.
    /// </summary>
    [Fact]
    public async Task Repaired_entry_keeps_winning_through_flush_compaction_and_restart()
    {
        var dir = Path.Combine(_fx.Root, "bucket");
        var x = new byte[4096];
        Random.Shared.NextBytes(x);
        var filler = new byte[256];
        Random.Shared.NextBytes(filler);
        var xHash = HashOf(x);

        IndexEntry rotted, fresh, fill;
        using (var handler = NewHandler(dir))
        {
            await handler.WriteIndexedDataAsync(xHash, x);
            await handler.WriteIndexedDataAsync(HashOf(filler), filler);
            var index = await handler.SnapshotIndexAsync(Ct);
            rotted = index[xHash];
            fill = index[HashOf(filler)];
        }

        StoreFixture.FlipBit(PackOf(dir, rotted.FileNo), rotted.Offset + 21 + 10);
        using (var handler = NewHandler(dir))
        {
            (await handler.WriteIndexedDataAsync(xHash, x)).WasNew.Should().BeTrue();
            fresh = (await handler.SnapshotIndexAsync(Ct))[xHash];
        }

        // Craft the state just before a flush that triggers compaction: 16 level-0 segments, the
        // oldest of which still names the rotted copy, and a log one record short of the flush
        // threshold that names the fresh copy. Filler hashes all point at one valid entry.
        File.Delete(Path.Combine(dir, "chunkst00.log"));
        for (var seq = 0; seq < 16; seq++)
        {
            var entries = Enumerable.Range(0, 8).Select(_ => (RandomHash(), fill)).ToList();
            if (seq == 0)
                entries.Add((xHash, rotted));
            await SortedIndexSegment.WriteAsync(Path.Combine(dir, $"chunkst00.seg-0{seq:D2}.idx"), entries.OrderBy(static e => e.Item1).ToList(), Ct);
        }

        await using (var log = new BinaryWriter(File.Create(Path.Combine(dir, "chunkst00.log"))))
        {
            for (var i = 0; i < 4094; i++)
                IndexLogParser.WriteRecord(log, RandomHash(), fill.FileNo, fill.Offset, fill.Length);
            IndexLogParser.WriteRecord(log, xHash, fresh.FileNo, fresh.Offset, fresh.Length);
        }

        using (var handler = NewHandler(dir))
        {
            (await ReadAsync(handler, xHash)).Should().Equal(x, "the log shadows the segments");

            // The 4096th log entry: flush to seg-016, then compact seg-000..seg-015 into seg-100.
            var y = new byte[300];
            Random.Shared.NextBytes(y);
            await handler.WriteIndexedDataAsync(HashOf(y), y);

            Directory.GetFiles(dir, "chunkst00.seg-1*.idx").Should().ContainSingle("compaction must have run");
            (await ReadAsync(handler, xHash)).Should().Equal(x, "the flushed level-0 segment is newer than the compacted level-1 one");
            (await handler.SnapshotIndexAsync(Ct))[xHash].Should().Be(fresh);
        }

        using (var handler = NewHandler(dir))
        {
            (await ReadAsync(handler, xHash)).Should().Equal(x, "after a restart too");
            (await handler.SnapshotIndexAsync(Ct))[xHash].Should().Be(fresh);
        }
    }

    [Fact]
    public async Task Compaction_keeps_the_newest_entry_of_a_hash_indexed_in_two_merged_segments()
    {
        var dir = Path.Combine(_fx.Root, "bucket");
        var x = new byte[4096];
        Random.Shared.NextBytes(x);
        var filler = new byte[256];
        Random.Shared.NextBytes(filler);
        var xHash = HashOf(x);

        IndexEntry rotted, fresh, fill;
        using (var handler = NewHandler(dir))
        {
            await handler.WriteIndexedDataAsync(xHash, x);
            await handler.WriteIndexedDataAsync(HashOf(filler), filler);
            var index = await handler.SnapshotIndexAsync(Ct);
            rotted = index[xHash];
            fill = index[HashOf(filler)];
        }

        StoreFixture.FlipBit(PackOf(dir, rotted.FileNo), rotted.Offset + 21 + 10);
        using (var handler = NewHandler(dir))
        {
            await handler.WriteIndexedDataAsync(xHash, x);
            fresh = (await handler.SnapshotIndexAsync(Ct))[xHash];
        }

        File.Delete(Path.Combine(dir, "chunkst00.log"));
        for (var seq = 0; seq < 16; seq++)
        {
            var entries = Enumerable.Range(0, 8).Select(_ => (RandomHash(), fill)).ToList();
            if (seq == 0) entries.Add((xHash, rotted));   // oldest
            if (seq == 15) entries.Add((xHash, fresh));   // newest
            await SortedIndexSegment.WriteAsync(Path.Combine(dir, $"chunkst00.seg-0{seq:D2}.idx"), entries.OrderBy(static e => e.Item1).ToList(), Ct);
        }

        await using (var log = new BinaryWriter(File.Create(Path.Combine(dir, "chunkst00.log"))))
        {
            for (var i = 0; i < 4095; i++)
                IndexLogParser.WriteRecord(log, RandomHash(), fill.FileNo, fill.Offset, fill.Length);
        }

        using var reopened = NewHandler(dir);
        (await ReadAsync(reopened, xHash)).Should().Equal(x);

        var y = new byte[300];
        Random.Shared.NextBytes(y);
        await reopened.WriteIndexedDataAsync(HashOf(y), y);

        Directory.GetFiles(dir, "chunkst00.seg-1*.idx").Should().ContainSingle();
        (await ReadAsync(reopened, xHash)).Should().Equal(x, "the merge keeps the entry of the newest segment");
    }

    [Fact]
    public async Task Replace_stores_a_new_entry_over_an_intact_one_and_skips_identical_bytes()
    {
        var dir = Path.Combine(_fx.Root, "bucket");
        var key = RandomHash();
        var first = new byte[100];
        var second = new byte[120];
        Random.Shared.NextBytes(first);
        Random.Shared.NextBytes(second);

        using var handler = new IndexedPackFileHandler(dir, "fileDefs", "t00", 1024 * 1024, _ => key);
        await handler.WriteIndexedDataAsync(key, first);
        (await handler.WriteIndexedDataAsync(key, second)).WasNew.Should().BeFalse("an intact entry is never replaced by a plain write");

        (await handler.ReplaceIndexedDataAsync(key, second, "proven wrong")).Should().BeTrue();
        (await handler.ReadIndexedDataAsync(key)).Should().Equal(second);
        (await handler.ReplaceIndexedDataAsync(key, second, "again")).Should().BeFalse("identical bytes are not stored twice");
    }

    [Fact]
    public async Task Index_only_lookup_reports_unindexed_chunks_and_chunks_whose_pack_is_gone_or_short()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 2048);
        const long tinyPacks = 64;
        await using (var store = _fx.NewStore(maxPackSize: tinyPacks))
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p); // packs 0, 1, 2

            // Into a segment: segment entries are not checked against the packs when a bucket is
            // opened, so only the lookup itself can notice what follows.
            (await store.RebuildStorageAsync()).Should().BeTrue();
        }

        File.Delete(_fx.PackPath(prefix, 0));
        StoreFixture.SetLength(_fx.PackPath(prefix, 1), 30);
        var unknown = RandomHash();

        await using var reopened = _fx.NewStore(maxPackSize: tinyPacks);
        var notStored = await reopened.FindChunksNotStoredAsync([HashOf(payloads[0]), HashOf(payloads[1]), HashOf(payloads[2]), unknown], Ct);

        notStored.Should().BeEquivalentTo([HashOf(payloads[0]), HashOf(payloads[1]), unknown]);
    }

    /// <summary>
    /// The cost of the index-only check that publish negotiation and finalize now run over every
    /// chunk of a release. Printed, not asserted against a tight bound: timings depend on the
    /// machine. Cold = every bucket handler opened for the first time (each open loads the bucket's
    /// index and validates its append-pack tail); warm = the same lookup again.
    /// </summary>
    [Fact]
    public async Task Index_only_lookup_cost_for_a_release_of_twenty_thousand_chunks()
    {
        // Writes 20 000 chunks with two fsyncs each: minutes on a laptop disk, so opt-in.
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BINSTASH_MEASURE") == "1", "set BINSTASH_MEASURE=1 to run the measurement");

        const int chunkCount = 20_000;
        var payloads = Enumerable.Range(0, chunkCount).Select(i =>
        {
            var p = new byte[64];
            BitConverter.TryWriteBytes(p, i);
            p[8] = 0x5A;
            return p;
        }).ToList();

        var writeTime = Stopwatch.StartNew();
        await using (var store = new ObjectStore(_fx.Root, maxOpenHandlers: 256))
        {
            await Parallel.ForEachAsync(payloads, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct },
                async (p, _) => await store.WriteChunkAsync(p));
        }
        writeTime.Stop();

        var hashes = payloads.Select(HashOf).ToList();
        await using var reopened = new ObjectStore(_fx.Root, maxOpenHandlers: 256);

        var cold = Stopwatch.StartNew();
        (await reopened.FindChunksNotStoredAsync(hashes, Ct)).Should().BeEmpty();
        cold.Stop();

        var warm = Stopwatch.StartNew();
        (await reopened.FindChunksNotStoredAsync(hashes, Ct)).Should().BeEmpty();
        warm.Stop();

        var buckets = hashes.Select(static h => h.ToHexString()[..3]).Distinct().Count();
        TestContext.Current.SendDiagnosticMessage(
            $"index-only lookup of {chunkCount} chunks in {buckets} buckets (LRU 256 handlers): cold {cold.ElapsedMilliseconds} ms, " +
            $"warm {warm.ElapsedMilliseconds} ms (store written in {writeTime.ElapsedMilliseconds} ms)");
        Console.WriteLine($"[measure] index-only lookup {chunkCount} chunks / {buckets} buckets: cold {cold.ElapsedMilliseconds} ms, warm {warm.ElapsedMilliseconds} ms");

        cold.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60), "a sanity bound only");
    }

    /// <summary>
    /// The cost of reading back an existing entry on a duplicate write, compared with the old
    /// blind deduplication. Printed for the record.
    /// </summary>
    [Fact]
    public async Task Duplicate_write_verification_cost()
    {
        var payloads = Enumerable.Range(0, 200).Select(static _ =>
        {
            var p = new byte[64 * 1024];
            Random.Shared.NextBytes(p);
            return p;
        }).ToList();
        await using var store = _fx.NewStore(maxPackSize: 64L * 1024 * 1024);
        foreach (var p in payloads) await store.WriteChunkAsync(p);

        var sw = Stopwatch.StartNew();
        foreach (var p in payloads)
            (await store.WriteChunkAsync(p)).WasNew.Should().BeFalse();
        sw.Stop();

        var perHit = sw.Elapsed.TotalMilliseconds / payloads.Count;
        Console.WriteLine($"[measure] duplicate write of a 64 KiB chunk incl. read-back verification: {perHit:F3} ms per duplicate");
        TestContext.Current.SendDiagnosticMessage($"duplicate write of a 64 KiB chunk incl. read-back verification: {perHit:F3} ms per duplicate");
    }

    private IndexedPackFileHandler NewHandler(string dir)
        => new(dir, "chunks", "t00", 64L * 1024 * 1024, static data => new Hash32(Blake3.Hasher.Hash(data).AsSpan()));

    private static string PackOf(string dir, int fileNo) => Path.Combine(dir, $"chunkst00-{fileNo}.pack");

    private static Task<byte[]> ReadAsync(IndexedPackFileHandler handler, Hash32 hash) => handler.ReadIndexedDataAsync(hash);
}
