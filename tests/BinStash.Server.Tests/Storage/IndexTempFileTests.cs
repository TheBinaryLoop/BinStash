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

using BinStash.Infrastructure.Storage.Durability;
using BinStash.Infrastructure.Storage.Indexing;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Index files (log rewrite, segments, bloom filters, degraded and retired markers) are written
/// through <see cref="DurableFile"/>, so a crash mid-write strands a <c>*.bstmp</c> temp file next
/// to the bucket's files. Those are removed when the store is opened — the one point where the
/// store lock is held and no bucket handler exists — and are never mistaken for index files.
/// </summary>
public sealed class IndexTempFileTests : IDisposable
{
    private const long TinyPackSize = 512;

    private readonly StoreFixture _fx = new("binstash-index-temp");

    public void Dispose() => _fx.Dispose();

    /// <summary>Nine chunks: eight in one segment (after a rebuild), the ninth in the log.</summary>
    private async Task<(string Prefix, List<byte[]> Payloads)> SegmentPlusLogBucketAsync()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(9);
        await using var store = _fx.NewStore(TinyPackSize);
        for (var i = 0; i < 8; i++) await store.WriteChunkAsync(payloads[i]);
        (await store.RebuildStorageAsync()).Should().BeTrue();
        await store.WriteChunkAsync(payloads[8]);
        return (prefix, payloads);
    }

    private static string Orphan(string finalPath) => $"{finalPath}.{Guid.NewGuid():N}{DurableFile.TempSuffix}";

    /// <summary>Temp files beside every kind of index file, with garbage that would not load as one.</summary>
    private List<string> PlantOrphans(string prefix)
    {
        var dir = _fx.BucketDir(prefix);
        var segment = Assert.Single(_fx.Segments(prefix));
        var orphans = new List<string>
        {
            Orphan(segment),
            Orphan(Path.ChangeExtension(segment, ".bloom")),
            Orphan(_fx.LogPath(prefix)),
            Orphan(Path.Combine(dir, $"chunks{prefix}{IndexedPackFileHandler.DegradedMarkerSuffix}")),
            Orphan(Path.Combine(dir, $"chunks{prefix}-0{IndexedPackFileHandler.RetiredMarkerSuffix}")),
            Orphan(_fx.PackPath(prefix, 0)),
        };

        foreach (var path in orphans)
            File.WriteAllBytes(path, [0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3]);

        return orphans;
    }

    [Fact]
    public async Task Opening_a_store_removes_index_temp_files_a_crash_left_behind()
    {
        var (prefix, payloads) = await SegmentPlusLogBucketAsync();
        var orphans = PlantOrphans(prefix);

        // Left by the previous atomic-write helper, which used a fixed ".tmp" suffix.
        var legacy = new[] { _fx.LogPath(prefix) + ".tmp", Assert.Single(_fx.Segments(prefix)) + ".tmp" };
        foreach (var path in legacy)
            File.WriteAllBytes(path, [1, 2, 3]);

        // The old pack rewrite deleted the pack before renaming this over it, so after a crash in
        // between it can be the only copy of the data. It must survive.
        var packTemp = _fx.PackPath(prefix, 0) + ".tmp";
        File.WriteAllBytes(packTemp, [4, 5, 6]);

        await using var store = _fx.NewStore(TinyPackSize);

        store.OrphanTempFilesRemoved.Should().Be(orphans.Count + legacy.Length);
        orphans.Concat(legacy).Should().AllSatisfy(p => File.Exists(p).Should().BeFalse());
        File.Exists(packTemp).Should().BeTrue();

        foreach (var p in payloads)
            (await _fx.TryRead(store, p)).Should().Be("OK");
        store.Integrity.DegradedBuckets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_temp_file_beside_index_files_is_never_read_as_one()
    {
        var (prefix, payloads) = await SegmentPlusLogBucketAsync();

        // Opened first, so the open-time sweep has run; the bucket handler loads on the first
        // read below, with the temp files present.
        await using var store = _fx.NewStore(TinyPackSize);
        var orphans = PlantOrphans(prefix);

        foreach (var p in payloads)
            (await _fx.TryRead(store, p)).Should().Be("OK");
        store.Integrity.DegradedBuckets.Should().BeEmpty("a garbage temp file taken for a segment or marker would degrade the bucket");

        // Publishing a new index must neither pick a sequence number from a temp file nor
        // treat one as a stale segment.
        (await store.RebuildStorageAsync()).Should().BeTrue();
        _fx.Segments(prefix).Should().ContainSingle().Which.Should().MatchRegex(@"\.seg-0\d\d\.idx$");
        foreach (var p in payloads)
            (await _fx.TryRead(store, p)).Should().Be("OK");
        orphans.Should().AllSatisfy(p => File.Exists(p).Should().BeTrue("only the open-time sweep removes temp files"));
    }
}
