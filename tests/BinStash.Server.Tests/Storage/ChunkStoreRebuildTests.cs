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

using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Index rebuild over damaged packs (audit F04/F13–F15, experiments E11, E13): a damaged entry
/// is skipped and reported, and every valid entry around it is re-indexed.
/// </summary>
public sealed class ChunkStoreRebuildTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-rebuild");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task E11_rebuild_skips_a_rotted_entry_keeps_its_siblings_and_lets_a_reupload_repair_it()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 4096);
        await using (var store = _fx.NewStore())
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.FlipBit(_fx.PackPath(prefix, 0), 21 + 10); // inside payload[0]'s body

        await using (var store = _fx.NewStore())
        {
            (await _fx.TryRead(store, payloads[0])).Should().StartWith("InvalidDataException", "rot is detected on read");

            (await store.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", store.RebuildFailures));
            store.RebuildSkippedEntries.Should().ContainSingle()
                .Which.Should().Contain($"chunks/{prefix}").And.Contain($"chunks{prefix}-0.pack@0+").And.Contain("checksum mismatch");

            (await _fx.TryRead(store, payloads[1])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[2])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[0])).Should().StartWith("KeyNotFoundException", "a damaged entry is no longer indexed");

            // With the bad entry out of the index, a re-upload stores the bytes again.
            (await store.WriteChunkAsync(payloads[0])).WasNew.Should().BeTrue();
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
        }
    }

    [Fact]
    public async Task Rebuild_from_packs_alone_recovers_every_intact_entry_around_garbage_and_a_bad_length()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(5, payloadSize: 1024);
        var pack = _fx.PackPath(prefix, 0);

        await using (var store = _fx.NewStore())
        {
            await store.WriteChunkAsync(payloads[0]);
            await store.WriteChunkAsync(payloads[1]);
        }

        // Pre-fix layout: garbage between entries, then more entries.
        StoreFixture.AppendBytes(pack, Enumerable.Range(0, 777).Select(static i => (byte)(i * 13)).ToArray());
        StoreFixture.AppendBytes(pack, await _fx.DonorEntryAsync(payloads[2]));
        var thirdStart = new FileInfo(pack).Length;
        StoreFixture.AppendBytes(pack, await _fx.DonorEntryAsync(payloads[3]));
        StoreFixture.AppendBytes(pack, await _fx.DonorEntryAsync(payloads[4]));

        // A corrupt compressed-length field: a trusting reader would allocate ~2 GiB or read
        // straight through the next entry.
        StoreFixture.FlipBit(pack, thirdStart + 12, bit: 6);

        File.Delete(_fx.LogPath(prefix)); // the log is lost too

        await using var reopened = _fx.NewStore();
        (await reopened.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", reopened.RebuildFailures));

        foreach (var i in new[] { 0, 1, 2, 4 })
            (await _fx.TryRead(reopened, payloads[i])).Should().Be("OK", $"entry {i} is intact");

        (await _fx.TryRead(reopened, payloads[3])).Should().StartWith("KeyNotFoundException");
        reopened.RebuildSkippedEntries.Should().HaveCount(2, "one garbage range and one damaged entry");
    }

    [Fact]
    public async Task Torn_tail_of_a_sealed_pack_with_the_log_lost_is_rebuildable()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(6, payloadSize: 256);

        await using (var store = _fx.NewStore(maxPackSize: 512))
        {
            foreach (var p in payloads.Take(4))
                await store.WriteChunkAsync(p);
        }

        _fx.Packs(prefix).Length.Should().BeGreaterThan(1);
        StoreFixture.AppendBytes(_fx.PackPath(prefix, 0), new byte[64]); // sealed pack, never appended to again
        File.Delete(_fx.LogPath(prefix));

        await using var reopened = _fx.NewStore(maxPackSize: 512);
        (await reopened.RebuildStorageAsync()).Should().BeTrue(string.Join(" | ", reopened.RebuildFailures));
        foreach (var p in payloads.Take(4))
            (await _fx.TryRead(reopened, p)).Should().Be("OK");
    }

    [Fact]
    public async Task Rebuild_of_an_untouched_store_does_not_materialise_index_files_in_empty_buckets()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(1);
        await using var store = _fx.NewStore();
        await store.WriteChunkAsync(payloads[0]);

        (await store.RebuildStorageAsync()).Should().BeTrue();

        var logs = Directory.GetFiles(_fx.Root, "*.log", SearchOption.AllDirectories);
        logs.Should().OnlyContain(l => Path.GetFileName(l) == $"chunks{prefix}.log",
            "an empty log in every bucket made each later GC sweep open all 8192 handlers (E12's handler churn)");
        (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
    }
}
