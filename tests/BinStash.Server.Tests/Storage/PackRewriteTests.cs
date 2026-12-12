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

using System.Security.Cryptography;
using BinStash.Contracts.Hashing;
using BinStash.Core.Entities;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Durability;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Infrastructure.Storage.Indexing;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// <c>RebuildPackFilesAsync</c> — reached from a store rebuild when a legacy store has file
/// definitions in the wrong prefix bucket (audit F17, experiment E9).
/// </summary>
/// <remarks>
/// It took the bucket's write lock and then called the index rebuild, which waits on the same
/// non-reentrant lock, so it never returned and wedged the bucket for every writer. Every test
/// here bounds the call with a timeout so a regression fails in seconds instead of hanging the
/// suite; on a timeout the store is deliberately not disposed, because disposal waits for the
/// lease the wedged call still holds.
/// </remarks>
public sealed class PackRewriteTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly StoreFixture _fx = new("binstash-pack-rewrite");

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Awaits <paramref name="task"/>, failing (not hanging) if it does not finish in time.</summary>
    private static async Task<T> WithinDeadline<T>(Task<T> task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(Deadline, Ct)) != task)
            Assert.Fail($"{what} did not complete within {Deadline.TotalSeconds:0}s — the pack rewrite is deadlocked (audit E9).");

        return await task;
    }

    private static async Task<IndexedPackFileHandler> HandlerAsync(ObjectStore store, GcObjectCategory category, string prefix)
    {
        // The lease is not disposed on purpose: the handler must stay open for the call, and the
        // store's own disposal releases everything.
        var lease = await store.AcquireGcHandlerAsync(new GcBucketId(category, prefix), Ct);
        return lease.Handler;
    }

    [Fact]
    public async Task E9_pack_rewrite_on_a_freshly_opened_bucket_completes()
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3);
        await using (var writer = _fx.NewStore())
            foreach (var p in payloads) await writer.WriteChunkAsync(p);

        var store = _fx.NewStore();
        var handler = await HandlerAsync(store, GcObjectCategory.Chunk, prefix);

        var ok = await WithinDeadline(handler.RebuildPackFilesAsync(), "RebuildPackFilesAsync");

        ok.Should().BeTrue();
        foreach (var p in payloads)
            (await _fx.TryRead(store, p)).Should().Be("OK");

        // The bucket is usable for writers afterwards — the wedge took the write lock for good.
        var extra = StoreFixture.PayloadsInOneBucket(4).Payloads[3];
        await WithinDeadline(store.WriteChunkAsync(extra), "a write after the rewrite");
        (await _fx.TryRead(store, extra)).Should().Be("OK");

        await store.DisposeAsync();
    }

    [Fact]
    public async Task Pack_rewrite_with_the_append_stream_open_completes()
    {
        // Written by the same store, so the bucket's append stream is open on the pack; on
        // Windows that used to make the in-place replace fail with a sharing violation.
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3);
        var store = _fx.NewStore();
        foreach (var p in payloads) await store.WriteChunkAsync(p);
        var handler = await HandlerAsync(store, GcObjectCategory.Chunk, prefix);

        var dropped = payloads[1];
        var ok = await WithinDeadline(
            handler.RebuildPackFilesAsync(blob => !blob.AsSpan().SequenceEqual(dropped)),
            "RebuildPackFilesAsync");

        ok.Should().BeTrue();
        (await _fx.TryRead(store, payloads[0])).Should().Be("OK");
        (await _fx.TryRead(store, payloads[2])).Should().Be("OK");
        (await _fx.TryRead(store, dropped)).Should().StartWith("KeyNotFoundException");
        store.Integrity.DegradedBuckets.Should().BeEmpty("the index rebuild that ends the rewrite clears the in-progress state");
        File.Exists(Path.Combine(_fx.BucketDir(prefix), $"chunks{prefix}{IndexedPackFileHandler.DegradedMarkerSuffix}")).Should().BeFalse();
        Directory.GetFiles(_fx.Root, "*" + DurableFile.TempSuffix, SearchOption.AllDirectories).Should().BeEmpty();
        Directory.GetFiles(_fx.Root, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();

        // Still writable: the append stream reopens on the next write.
        await WithinDeadline(store.WriteChunkAsync(dropped), "a write after the rewrite");
        (await _fx.TryRead(store, dropped)).Should().Be("OK");

        await store.DisposeAsync();
    }

    [Fact]
    public async Task Store_rebuild_relocates_a_misrouted_file_definition_without_deadlocking()
    {
        var (wrongPrefix, correctPrefix, misrouted, fileHash) = await PlantMisroutedFileDefinitionAsync();
        var local = await PlantCorrectlyRoutedFileDefinitionAsync(wrongPrefix);

        var store = _fx.NewStore();
        var ok = await WithinDeadline(store.RebuildStorageAsync(), "RebuildStorageAsync");

        ok.Should().BeTrue(string.Join("; ", store.RebuildFailures));
        (await store.ReadFileDefinitionBlobAsync(fileHash)).Should().Equal(misrouted);
        (await store.ReadFileDefinitionBlobAsync(local.FileHash)).Should().Equal(local.Blob, "the bucket's own entry survives the rewrite");

        // The misrouted copy is gone from the source bucket's pack, and nothing is left degraded.
        var sourcePack = Path.Combine(_fx.Root, "FileDefs", wrongPrefix[..2], $"fileDefs{wrongPrefix}-0.pack");
        (await StoreFixture.StrictEntryCountAsync(sourcePack)).Should().Be(1);
        store.Integrity.DegradedBuckets.Should().BeEmpty();
        correctPrefix.Should().NotBe(wrongPrefix);

        await store.DisposeAsync();
    }

    [Fact]
    public async Task A_pack_with_a_damaged_entry_is_left_untouched_and_not_laundered()
    {
        // Misrouted entry, then the entry that gets damaged, then a valid one — so the damage is
        // in the middle of the pack, not a torn tail that crash recovery would handle instead.
        var (wrongPrefix, _, _, _) = await PlantMisroutedFileDefinitionAsync();
        await PlantCorrectlyRoutedFileDefinitionAsync(wrongPrefix);
        await PlantCorrectlyRoutedFileDefinitionAsync(wrongPrefix);

        var sourcePack = Path.Combine(_fx.Root, "FileDefs", wrongPrefix[..2], $"fileDefs{wrongPrefix}-0.pack");
        var firstEnd = await StoreFixture.FirstEntryEndAsync(sourcePack);
        StoreFixture.FlipBit(sourcePack, firstEnd + 30); // inside the second entry's payload
        var before = SHA256.HashData(await File.ReadAllBytesAsync(sourcePack, Ct));

        var store = _fx.NewStore();
        await WithinDeadline(store.RebuildStorageAsync(), "RebuildStorageAsync");

        SHA256.HashData(await File.ReadAllBytesAsync(sourcePack, Ct)).Should().Equal(before,
            "copying around damage would either lose it or re-checksum it into a valid-looking entry");
        store.RebuildSkippedEntries.Should().ContainSingle(s => s.Contains($"fileDefs/{wrongPrefix}"), "the damage is still reported");
        (await StoreFixture.StrictEntryCountAsync(sourcePack)).Should().Be(3, "nothing was copied, dropped or truncated");

        await store.DisposeAsync();
    }

    // -----------------------------------------------------------------------
    // Planting legacy state

    private static FileDefinitionRecord RecordFor(Hash32 fileHash) => new()
    {
        FileHash = fileHash,
        FileLength = 1234,
        ChunkHashes = [StoreFixture.HashOf([1, 2, 3])]
    };

    private static Hash32 RandomHash(Func<string, bool> prefixMatches)
    {
        while (true)
        {
            var hash = new Hash32(RandomNumberGenerator.GetBytes(32));
            if (prefixMatches(hash.ToHexString()[..3]))
                return hash;
        }
    }

    /// <summary>
    /// Writes a file-definition record into a bucket its file hash does not belong to, the way a
    /// pre-FileHash store keyed them, using a raw bucket handler before any store is opened.
    /// </summary>
    private async Task<(string WrongPrefix, string CorrectPrefix, byte[] Blob, Hash32 FileHash)> PlantMisroutedFileDefinitionAsync()
    {
        var fileHash = RandomHash(static _ => true);
        var correctPrefix = fileHash.ToHexString()[..3];
        var wrongPrefix = correctPrefix == "000" ? "001" : "000";
        var blob = RecordFor(fileHash).Serialize();

        // The legacy key (a hash of the record) also sits in the wrong bucket.
        var legacyKey = RandomHash(p => p == wrongPrefix);
        using (var handler = new IndexedPackFileHandler(Path.Combine(_fx.Root, "FileDefs", wrongPrefix[..2]), "fileDefs", wrongPrefix, 1024 * 1024, _ => legacyKey))
            await handler.WriteIndexedDataAsync(legacyKey, blob);

        return (wrongPrefix, correctPrefix, blob, fileHash);
    }

    private async Task<(Hash32 FileHash, byte[] Blob)> PlantCorrectlyRoutedFileDefinitionAsync(string prefix)
    {
        var fileHash = RandomHash(p => p == prefix);
        var blob = RecordFor(fileHash).Serialize();

        using (var handler = new IndexedPackFileHandler(Path.Combine(_fx.Root, "FileDefs", prefix[..2]), "fileDefs", prefix, 1024 * 1024, _ => fileHash))
            await handler.WriteIndexedDataAsync(fileHash, blob);

        return (fileHash, blob);
    }
}
