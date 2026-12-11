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

using BinStash.Core.Storage;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Durability;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// The read-only store verification (audit F15, remediation 8): every entry is checksum-verified
/// and re-hashed, every index entry is checked against the pack, and nothing is modified.
/// </summary>
public sealed class ChunkStoreVerifyTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-verify");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(List<StoreVerifyBucketReport> Reports, List<StoreVerifyFinding> Findings)> VerifyAsync(ObjectStore store)
    {
        var reports = new List<StoreVerifyBucketReport>();
        await store.VerifyAsync(new InlineProgress(reports.Add), Ct);
        return (reports, reports.SelectMany(static r => r.Findings).ToList());
    }

    [Fact]
    public async Task Healthy_store_verifies_clean_and_counts_every_entry()
    {
        var (_, payloads) = StoreFixture.PayloadsInOneBucket(5);
        await using var store = _fx.NewStore();
        foreach (var p in payloads) await store.WriteChunkAsync(p);

        var (reports, findings) = await VerifyAsync(store);
        reports.Should().HaveCount(8192, "every bucket of both categories is reported");
        reports.Sum(static r => r.EntriesVerified).Should().Be(5);
        findings.Should().BeEmpty();
    }

    [Fact]
    public async Task E7_misdirected_index_entries_are_reported_with_their_hashes()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(2);
        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            (await store.RebuildStorageAsync()).Should().BeTrue();
        }

        // Swap the location fields of the two segment records (8-byte header, 48-byte records).
        var seg = Assert.Single(_fx.Segments(prefix));
        var bytes = await File.ReadAllBytesAsync(seg, Ct);
        var a = bytes.AsSpan(8 + 32, 16).ToArray();
        var b = bytes.AsSpan(8 + 48 + 32, 16).ToArray();
        a.CopyTo(bytes, 8 + 48 + 32);
        b.CopyTo(bytes, 8 + 32);
        // In place and without truncating: the store that wrote the segment may still map it.
        await using (var fs = new FileStream(seg, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            await fs.WriteAsync(bytes, Ct);

        await using var reopened = _fx.NewStore();
        var (_, findings) = await VerifyAsync(reopened);
        findings.Should().HaveCount(2).And.OnlyContain(static f => f.Kind == StoreVerifyFindingKinds.MisdirectedObject);
        findings.Select(static f => f.ObjectHash).Should().BeEquivalentTo(payloads.Select(static p => StoreFixture.HashOf(p).ToHexString()));
    }

    [Fact]
    public async Task Rotted_entry_lost_bytes_and_garbage_are_each_reported()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 2048);
        await using (var store = _fx.NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        var pack = _fx.PackPath(prefix, 0);
        StoreFixture.FlipBit(pack, 21 + 10);                                // rot in payload[0]
        var thirdStart = await ThirdEntryStartAsync(pack);
        StoreFixture.SetLength(pack, thirdStart + 30);                       // payload[2] torn
        StoreFixture.AppendBytes(pack, new byte[100]);                       // plus zeros

        await using var reopened = _fx.NewStore();
        var (_, findings) = await VerifyAsync(reopened);

        findings.Should().Contain(f => f.Kind == StoreVerifyFindingKinds.CorruptObject
                                       && f.ObjectHash == StoreFixture.HashOf(payloads[0]).ToHexString()
                                       && f.Detail.Contains("checksum mismatch"));
        findings.Should().Contain(f => f.ObjectHash == StoreFixture.HashOf(payloads[2]).ToHexString() && f.AffectsObject);
        findings.Should().NotContain(f => f.ObjectHash == StoreFixture.HashOf(payloads[1]).ToHexString(), "the healthy sibling is fine");
    }

    [Fact]
    public async Task Verify_never_modifies_the_store_even_when_it_finds_repairable_damage()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 1024);
        await using (var store = _fx.NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.Truncate(_fx.LogPath(prefix), 5);
        StoreFixture.AppendBytes(_fx.PackPath(prefix, 0), new byte[777]);
        var before = Snapshot();

        await using (var store = _fx.NewStore())
        {
            var (_, findings) = await VerifyAsync(store);
            findings.Should().ContainSingle(static f => f.Kind == StoreVerifyFindingKinds.PendingTailRepair)
                .Which.Location.Should().EndWith("+777");
        }

        Snapshot().Should().BeEquivalentTo(before);
    }

    private Dictionary<string, (long, DateTime)> Snapshot()
        => Directory.GetFiles(_fx.Root, "*", SearchOption.AllDirectories)
            // The store lock and its informational owner file are rewritten each time a store is
            // opened; they are not store content.
            .Where(static f => Path.GetFileName(f) is not (StoreLock.FileName or StoreLock.OwnerFileName))
            .ToDictionary(static f => f, static f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)));

    private static async Task<long> ThirdEntryStartAsync(string pack)
    {
        var header = new byte[21];
        long position = 0;
        await using var fs = File.OpenRead(pack);
        for (var i = 0; i < 2; i++)
        {
            fs.Position = position;
            await fs.ReadExactlyAsync(header);
            position += 21 + BitConverter.ToUInt32(header, 9);
        }

        return position;
    }

    private sealed class InlineProgress(Action<StoreVerifyBucketReport> onReport) : IProgress<StoreVerifyBucketReport>
    {
        public void Report(StoreVerifyBucketReport value) => onReport(value);
    }
}
