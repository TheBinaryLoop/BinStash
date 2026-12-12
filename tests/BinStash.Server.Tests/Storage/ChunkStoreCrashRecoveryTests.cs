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
using BinStash.Infrastructure.Storage;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Crash recovery of a bucket's index log and append pack (audit F03/F04, experiments E3, E4,
/// E13), run against real on-disk stores. Every damage pattern here is what an interrupted
/// append, a disk-full error or a power loss leaves behind; the rule under test throughout is
/// that the damage is cut away before anything is appended after it, and that nothing valid is
/// ever cut with it.
/// </summary>
public sealed class ChunkStoreCrashRecoveryTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-crash-recovery");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // -----------------------------------------------------------------------
    // Torn index log (E4)

    [Fact]
    public async Task E4_torn_log_tail_is_cut_before_the_next_append_so_later_entries_survive_restarts()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(5);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        StoreFixture.Truncate(_fx.LogPath(prefix), 5); // tear the last record

        await using (var store = _fx.NewStore())
        {
            // The torn record's chunk is intact in the pack and gets re-indexed from there.
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");

            await store.WriteChunkAsync(payloads[2]);
            await store.WriteChunkAsync(payloads[3]);
            store.Integrity.DegradedBuckets.Should().BeEmpty("a single torn final record is ordinary crash damage");
            store.Integrity.RepairCount.Should().BeGreaterThan(0);
        }

        await using (var store = _fx.NewStore())
        {
            for (var i = 0; i < 4; i++)
                (await _fx.TryRead(store, payloads[i])).Should().Be("OK", $"chunk {i} must survive the second restart");

            store.Integrity.RepairCount.Should().Be(0, "the first restart already left a clean log");
        }

        _fx.LogRecordsParseCleanly(prefix).Should().BeTrue("no garbage record may be left in the log");
    }

    [Fact]
    public async Task Zero_filled_log_tail_is_truncated_without_degrading_the_bucket()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        var validLength = new FileInfo(_fx.LogPath(prefix)).Length;
        StoreFixture.AppendBytes(_fx.LogPath(prefix), new byte[4096]); // power loss: extended, never written

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[2]);
            store.Integrity.DegradedBuckets.Should().BeEmpty();
        }

        new FileInfo(_fx.LogPath(prefix)).Length.Should().BeGreaterThan(validLength).And.BeLessThan(validLength + 4096);

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads)
                (await _fx.TryRead(store, p)).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Log_damaged_before_its_tail_degrades_the_bucket_but_keeps_every_chunk_of_the_append_pack()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(4);

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads.Take(3))
                await store.WriteChunkAsync(p);
        }

        // The layout the pre-fix code produced: a torn record followed by records appended
        // after it, so everything behind the tear parses misaligned.
        var log = _fx.LogPath(prefix);
        var bytes = await File.ReadAllBytesAsync(log, Ct);
        var r0 = StoreFixture.FirstRecordLength(bytes);
        var r1 = StoreFixture.FirstRecordLength(bytes[r0..]);
        var damaged = bytes[..r0].Concat(bytes[r0..(r0 + r1 - 5)]).Concat(bytes[(r0 + r1)..]).ToArray();
        await File.WriteAllBytesAsync(log, damaged, Ct);

        await using (var store = _fx.NewStore())
        {
            // All three still live in the append pack, which is scanned past the last good record.
            foreach (var p in payloads.Take(3))
                (await _fx.TryRead(store, p)).Should().Be("OK");

            store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}");
            await store.WriteChunkAsync(payloads[3]);
        }

        // The repair erased the evidence, so the degraded state must have been persisted.
        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[3])).Should().Be("OK");
            store.Integrity.DegradedBuckets.Should().ContainKey($"chunks/{prefix}", "only a rebuild may clear it");

            (await store.RebuildStorageAsync()).Should().BeTrue();
            store.Integrity.DegradedBuckets.Should().BeEmpty();
        }

        await using (var store = _fx.NewStore())
        {
            store.Integrity.DegradedBuckets.Should().BeEmpty("the marker is gone after a successful rebuild");
            foreach (var p in payloads)
                (await _fx.TryRead(store, p)).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Log_record_beyond_the_pack_end_is_dropped_so_a_later_append_cannot_be_misread_as_it()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 512);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        // Log captured after the pack (an inconsistent live copy, or a pack write lost on power
        // loss): the last record points at bytes the pack does not have.
        var pack = _fx.PackPath(prefix, 0);
        var firstEntryEnd = await StoreFixture.FirstEntryEndAsync(pack);
        StoreFixture.SetLength(pack, firstEntryEnd);

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[1])).Should().StartWith("KeyNotFoundException", "its bytes are gone; a dedup hit on it would poison every later upload");
            var (wasNew, _) = await store.WriteChunkAsync(payloads[2]); // lands where payload[1] used to be
            wasNew.Should().BeTrue();
            (await store.WriteChunkAsync(payloads[1])).WasNew.Should().BeTrue("a re-upload must actually store the bytes again");
            store.Integrity.DegradedBuckets.Should().BeEmpty();
        }

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads)
                (await _fx.TryRead(store, p)).Should().Be("OK");
        }
    }

    // -----------------------------------------------------------------------
    // Torn pack tail (E3, E13)

    [Theory]
    [InlineData("partial-entry")]
    [InlineData("zero-fill")]
    public async Task E3_torn_pack_tail_is_cut_before_the_next_append_and_the_bucket_stays_rebuildable(string tornKind)
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(4, payloadSize: 2048);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        var pack = _fx.PackPath(prefix, 0);
        var cleanLength = new FileInfo(pack).Length;
        var garbage = tornKind == "partial-entry" ? HalfOf(await _fx.DonorEntryAsync(payloads[2])) : new byte[4096];
        StoreFixture.AppendBytes(pack, garbage);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[3]);
            for (var i = 0; i < 4; i++)
            {
                if (i != 2)
                    (await _fx.TryRead(store, payloads[i])).Should().Be("OK");
            }
        }

        var entries = await StoreFixture.StrictEntryCountAsync(pack);
        entries.Should().Be(3, "the torn bytes are gone and the new entry follows the last valid one directly");
        new FileInfo(pack).Length.Should().BeGreaterThan(cleanLength);

        await using (var store = _fx.NewStore())
        {
            (await store.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", store.RebuildFailures));
            foreach (var i in new[] { 0, 1, 3 })
                (await _fx.TryRead(store, payloads[i])).Should().Be("OK");
        }
    }

    private static byte[] HalfOf(byte[] bytes) => bytes[..(bytes.Length / 2)];

    [Fact]
    public async Task E13_torn_tail_then_append_then_lost_log_is_fully_recoverable()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 2048);
        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[0]);

        StoreFixture.AppendBytes(_fx.PackPath(prefix, 0), new byte[100]);

        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[1]);

        File.Delete(_fx.LogPath(prefix));

        await using var reopened = _fx.NewStore();
        (await reopened.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", reopened.RebuildFailures));
        (await _fx.TryRead(reopened, payloads[0])).Should().Be("OK");
        (await _fx.TryRead(reopened, payloads[1])).Should().Be("OK");
    }

    [Fact]
    public async Task Valid_entry_appended_but_never_logged_is_reindexed_and_never_truncated()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 1024);
        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[0]);

        // Crash between the pack append (fsync'd) and the log append.
        var pack = _fx.PackPath(prefix, 0);
        StoreFixture.AppendBytes(pack, await _fx.DonorEntryAsync(payloads[1]));
        var withOrphan = new FileInfo(pack).Length;

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");
            (await store.WriteChunkAsync(payloads[1])).WasNew.Should().BeFalse("the orphan was re-indexed, not duplicated");
            await store.WriteChunkAsync(payloads[2]);
        }

        (await StoreFixture.StrictEntryCountAsync(pack)).Should().Be(3);
        new FileInfo(pack).Length.Should().BeGreaterThan(withOrphan);

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads)
                (await _fx.TryRead(store, p)).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Damage_followed_by_valid_entries_is_left_in_place()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(4, payloadSize: 1024);
        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[0]);

        // The pre-fix layout: garbage in the middle, valid entries appended after it, the last
        // of which never made it into the log.
        var pack = _fx.PackPath(prefix, 0);
        StoreFixture.AppendBytes(pack, new byte[300]);
        StoreFixture.AppendBytes(pack, await _fx.DonorEntryAsync(payloads[1]));
        var lengthBefore = new FileInfo(pack).Length;

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK", "an entry behind damage is still valid and is re-indexed");
            await store.WriteChunkAsync(payloads[2]);
        }

        new FileInfo(pack).Length.Should().BeGreaterThan(lengthBefore, "nothing before the new entry was cut");

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads.Take(3))
                (await _fx.TryRead(store, p)).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Only_record_torn_to_its_hash_plus_zero_tail_is_repaired_before_the_next_append()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(2, payloadSize: 4096);
        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[0]);

        var pack = _fx.PackPath(prefix, 0);
        var cleanLength = new FileInfo(pack).Length;
        StoreFixture.SetLength(_fx.LogPath(prefix), 32); // only the hash of the only record survived
        StoreFixture.AppendBytes(pack, new byte[4096]);

        await using (var store = _fx.NewStore())
            await store.WriteChunkAsync(payloads[1]);

        (await StoreFixture.StrictEntryCountAsync(pack)).Should().Be(2);
        new FileInfo(pack).Length.Should().BeLessThan(cleanLength + 4096);
        _fx.LogRecordsParseCleanly(prefix).Should().BeTrue();

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Opening_and_reading_a_damaged_bucket_does_not_modify_any_file()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(2, payloadSize: 1024);
        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        StoreFixture.Truncate(_fx.LogPath(prefix), 5);
        StoreFixture.AppendBytes(_fx.PackPath(prefix, 0), new byte[512]);
        var snapshot = _fx.SnapshotBucketFiles(prefix);

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");
        }

        _fx.SnapshotBucketFiles(prefix).Should().BeEquivalentTo(snapshot, "repairs are deferred to the first write");
    }
}

/// <summary>Shared on-disk helpers for the crash-recovery and integrity tests.</summary>
internal sealed class StoreFixture : IDisposable
{
    public StoreFixture(string name) => Root = Path.Combine(Path.GetTempPath(), name, Guid.NewGuid().ToString("N"));

    public string Root { get; }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch { /* temp dir */ }
    }

    public ObjectStore NewStore(long maxPackSize = 1024 * 1024, string? root = null)
        => new(root ?? Root, maxOpenHandlers: 32, maxPackSize: maxPackSize);

    public static Hash32 HashOf(byte[] payload) => new(Blake3.Hasher.Hash(payload).AsSpan());

    public static (string Prefix, List<byte[]> Payloads) PayloadsInOneBucket(int count, int payloadSize = 64)
    {
        var byPrefix = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        for (var i = 0; i < 2_000_000; i++)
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

    public string BucketDir(string prefix, string category = "Chunks") => Path.Combine(Root, category, prefix[..2]);
    public string PackPath(string prefix, int no) => Path.Combine(BucketDir(prefix), $"chunks{prefix}-{no}.pack");
    public string LogPath(string prefix) => Path.Combine(BucketDir(prefix), $"chunks{prefix}.log");
    public string[] Segments(string prefix) => Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}.seg-*.idx");
    public string[] Packs(string prefix) => !Directory.Exists(BucketDir(prefix)) ? [] : Directory.GetFiles(BucketDir(prefix), $"chunks{prefix}-*.pack");

    public async Task<string> TryRead(ObjectStore store, byte[] payload)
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

    /// <summary>The exact pack-entry bytes <paramref name="payload"/> is stored as, made in a throwaway store.</summary>
    public async Task<byte[]> DonorEntryAsync(byte[] payload)
    {
        var donorRoot = Path.Combine(Root, "donor-" + Guid.NewGuid().ToString("N"));
        var prefix = HashOf(payload).ToHexString()[..3];
        await using (var donor = NewStore(root: donorRoot))
            await donor.WriteChunkAsync(payload);

        var bytes = await File.ReadAllBytesAsync(Path.Combine(donorRoot, "Chunks", prefix[..2], $"chunks{prefix}-0.pack"));
        Directory.Delete(donorRoot, true);
        return bytes;
    }

    public static void AppendBytes(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.Append);
        fs.Write(bytes);
    }

    public static void Truncate(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Open);
        fs.SetLength(fs.Length - bytes);
    }

    public static void SetLength(string path, long length)
    {
        using var fs = new FileStream(path, FileMode.Open);
        fs.SetLength(length);
    }

    public static void FlipBit(string path, long offset, int bit = 0)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        fs.Position = offset;
        var b = fs.ReadByte();
        fs.Position = offset;
        fs.WriteByte((byte)(b ^ (1 << bit)));
    }

    /// <summary>Header (21 bytes) plus compressed length of the first entry in a pack.</summary>
    public static async Task<long> FirstEntryEndAsync(string pack)
    {
        var header = new byte[21];
        await using var fs = File.OpenRead(pack);
        await fs.ReadExactlyAsync(header);
        return 21 + BitConverter.ToUInt32(header, 9);
    }

    /// <summary>Counts entries with a strict sequential parse that fails on any damage.</summary>
    public static async Task<int> StrictEntryCountAsync(string pack)
    {
        var count = 0;
        await using var fs = File.OpenRead(pack);
        var header = new byte[21];
        while (fs.Position < fs.Length)
        {
            await fs.ReadExactlyAsync(header);
            BitConverter.ToUInt32(header, 0).Should().Be(0x4B505342u, $"entry {count} at {fs.Position - 21} must start with the pack magic");
            var compressed = BitConverter.ToUInt32(header, 9);
            fs.Position += compressed;
            fs.Position.Should().BeLessThanOrEqualTo(fs.Length);
            count++;
        }

        return count;
    }

    /// <summary>Length of the first log record: 32 hash bytes plus three varints.</summary>
    public static int FirstRecordLength(byte[] log)
    {
        var position = 32;
        for (var field = 0; field < 3; field++)
        {
            while ((log[position] & 0x80) != 0)
                position++;
            position++;
        }

        return position;
    }

    /// <summary>Whether the bucket's log is a whole number of well-formed records.</summary>
    public bool LogRecordsParseCleanly(string prefix)
    {
        var log = File.ReadAllBytes(LogPath(prefix));
        var position = 0;
        while (position < log.Length)
        {
            if (log.Length - position < 35)
                return false;
            var rest = log[position..];
            if (rest.AsSpan(0, 32).IndexOfAnyExcept((byte)0) < 0)
                return false;
            position += FirstRecordLength(rest);
        }

        return position == log.Length;
    }

    public Dictionary<string, (long Length, DateTime Written)> SnapshotBucketFiles(string prefix)
        => Directory.GetFiles(BucketDir(prefix))
            .ToDictionary(static f => Path.GetFileName(f), static f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)));
}
