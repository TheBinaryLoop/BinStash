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
using BinStash.Infrastructure.Storage;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// GC compaction copies the live entries of a pack forward. It used to read them with checks
/// disabled, so a corrupt entry was re-checksummed into a valid-looking one in the new pack and the
/// damage became undetectable. Now it scans with validation: damage an index entry still points
/// into leaves the whole pack untouched (and is reported); damage nothing points into — such as the
/// copy a repair-by-upload superseded — is dropped, never copied.
/// </summary>
public sealed class CompactionDamageTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-compaction-damage");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Three 1 KiB entries fill pack 0; the fourth write rolls over to pack 1.</summary>
    private const long PackSize = 3000;

    private static readonly GarbageCollectionOptions Options = new() { MinimumPackGarbageRatio = 0, MergePacksBelowBytes = 0 };

    private static async Task<List<GcObjectRef>> StoredAsync(ObjectStore store, GcBucketId bucket)
    {
        var collector = store.GarbageCollector;
        var watermark = await collector.SnapshotWatermarkAsync(bucket, Ct);
        var stored = new List<GcObjectRef>();
        await foreach (var entry in collector.EnumerateBucketAsync(bucket, watermark, Ct))
            stored.Add(entry);
        return stored;
    }

    /// <summary>Random (so incompressible) 1 KiB payloads whose hashes share one bucket.</summary>
    private static (string Prefix, List<byte[]> Payloads) IncompressiblePayloadsInOneBucket(int count)
    {
        var byPrefix = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        while (true)
        {
            var payload = new byte[1024];
            Random.Shared.NextBytes(payload);
            var prefix = StoreFixture.HashOf(payload).ToHexString()[..3];
            if (!byPrefix.TryGetValue(prefix, out var list))
                byPrefix[prefix] = list = [];
            list.Add(payload);
            if (list.Count == count)
                return (prefix, list);
        }
    }

    /// <summary>The offset of the second entry in pack 0, plus a few bytes into its payload.</summary>
    private static async Task<long> InsideSecondEntryAsync(string pack) => await StoreFixture.FirstEntryEndAsync(pack) + 21 + 10;

    [Fact]
    public async Task A_pack_whose_live_entry_is_corrupt_is_left_untouched_and_reported()
    {
        var (prefix, payloads) = IncompressiblePayloadsInOneBucket(4);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var pack0 = _fx.PackPath(prefix, 0);

        await using (var store = _fx.NewStore(PackSize))
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.FlipBit(pack0, await InsideSecondEntryAsync(pack0)); // payloads[1], still referenced
        var before = await File.ReadAllBytesAsync(pack0, Ct);

        await using (var store = _fx.NewStore(PackSize))
        {
            var doomed = (await StoredAsync(store, bucket)).Where(s => s.Hash == StoreFixture.HashOf(payloads[0])).ToList();
            doomed.Should().ContainSingle().Which.FileNo.Should().Be(0);

            var result = await store.GarbageCollector.ReclaimAsync(bucket, doomed, Options, GcCompactionBudget.Unlimited, Ct);

            result.ReclaimedHashes.Should().BeEmpty("the pack holding the doomed object was not rewritten");
            result.DeferredObjects.Should().Be(1, "its tombstone must stay for a later run");
            result.Warnings.Should().Contain(w => w.Contains($"chunks{prefix}-0.pack untouched") && w.Contains("checksum mismatch"));

            (await _fx.TryRead(store, payloads[1])).Should().StartWith("InvalidDataException", "the damage must stay detectable, not be laundered");
            (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
            (await _fx.TryRead(store, payloads[2])).Should().Be("OK");
        }

        (await File.ReadAllBytesAsync(pack0, Ct)).Should().Equal(before, "a pack with damage is left byte for byte as it was");
        File.Exists(Path.ChangeExtension(pack0, ".retired")).Should().BeFalse();
        Directory.GetFiles(_fx.BucketDir(prefix), "*.pack").Should().HaveCount(2, "no compaction output was published");
    }

    [Fact]
    public async Task A_corrupt_copy_superseded_by_a_repair_is_dropped_and_the_rest_is_compacted()
    {
        var (prefix, payloads) = IncompressiblePayloadsInOneBucket(4);
        var bucket = new GcBucketId(GcObjectCategory.Chunk, prefix);
        var pack0 = _fx.PackPath(prefix, 0);

        await using (var store = _fx.NewStore(PackSize))
            foreach (var p in payloads) await store.WriteChunkAsync(p);

        StoreFixture.FlipBit(pack0, await InsideSecondEntryAsync(pack0));

        await using var reopened = _fx.NewStore(PackSize);
        (await reopened.WriteChunkAsync(payloads[1])).WasNew.Should().BeTrue("the re-upload repairs the corrupt entry");

        var doomed = (await StoredAsync(reopened, bucket)).Where(s => s.Hash == StoreFixture.HashOf(payloads[0])).ToList();
        var result = await reopened.GarbageCollector.ReclaimAsync(bucket, doomed, Options, GcCompactionBudget.Unlimited, Ct);

        result.ReclaimedHashes.Should().BeEquivalentTo([StoreFixture.HashOf(payloads[0])]);
        result.Warnings.Should().Contain(w => w.Contains("dropped damaged range") && w.Contains($"chunks{prefix}-0.pack@"));
        File.Exists(Path.ChangeExtension(pack0, ".retired")).Should().BeTrue("pack 0 was compacted");

        (await _fx.TryRead(reopened, payloads[0])).Should().StartWith("KeyNotFoundException");
        (await _fx.TryRead(reopened, payloads[1])).Should().Be("OK");
        (await _fx.TryRead(reopened, payloads[2])).Should().Be("OK");
        (await _fx.TryRead(reopened, payloads[3])).Should().Be("OK");

        // Nothing corrupt was carried into the compaction output: a verify of every live pack is clean.
        var verify = new List<BinStash.Core.Storage.StoreVerifyBucketReport>();
        await reopened.VerifyAsync(new SyncProgress<BinStash.Core.Storage.StoreVerifyBucketReport>(verify.Add), Ct);
        verify.SelectMany(static r => r.Findings).Should().BeEmpty("the retired pack 0 is no longer part of the bucket");
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
