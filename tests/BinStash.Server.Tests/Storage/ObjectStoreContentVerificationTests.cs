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
using BinStash.Core.Storage;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.FileDefinition;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Reads verify content end to end: what comes back must hash to the address that was asked
/// for. Regression tests for F10 in docs/data-integrity-assessment.md — experiment E7 showed a
/// misdirected index entry serving another chunk's bytes with no error.
/// </summary>
public sealed class ObjectStoreContentVerificationTests : IDisposable
{
    private const long OnePackSize = 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-content-verification", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ObjectStore NewStore(string? root = null)
        => new(root ?? _root, maxOpenHandlers: 32, maxPackSize: OnePackSize);

    private static Hash32 HashOf(byte[] payload) => new(Blake3.Hasher.Hash(payload).AsSpan());

    /// <summary>Distinct, equally sized payloads whose hashes share one 3-hex-digit bucket.</summary>
    private static (string Prefix, List<byte[]> Payloads) PayloadsInOneBucket(int count, int payloadSize = 64)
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

    private static string ChunkBucketDir(string root, string prefix) => Path.Combine(root, "Chunks", prefix[..2]);

    [Fact]
    public async Task Read_returns_the_requested_chunk_when_the_store_is_intact()
    {
        var (_, payloads) = PayloadsInOneBucket(2);
        await using var store = NewStore();
        foreach (var p in payloads)
            await store.WriteChunkAsync(p);

        foreach (var p in payloads)
            (await store.ReadChunkAsync(HashOf(p).ToHexString())).Should().Equal(p);
    }

    /// <summary>
    /// E7, inverted: the location fields of two segment records are swapped, so each hash points
    /// at the other chunk's intact pack entry. The pack checksum passes; only the content hash can
    /// tell. Asserted on the outcome — the read must fail and must never hand back the other
    /// chunk's bytes — so that it holds whichever layer detects the damage first.
    /// </summary>
    [Fact]
    public async Task E7_swapped_index_entries_are_detected_instead_of_serving_the_other_chunk()
    {
        var (prefix, payloads) = PayloadsInOneBucket(2);
        await using (var store = NewStore())
        {
            foreach (var p in payloads) await store.WriteChunkAsync(p);
            (await store.RebuildStorageAsync()).Should().BeTrue();
        }

        // Segment layout: 8 byte header, then 48-byte records [hash32][fileNo u32][offset u64][len u32].
        var seg = Directory.GetFiles(ChunkBucketDir(_root, prefix), $"chunks{prefix}.seg-*.idx").Should().ContainSingle().Subject;
        var bytes = await File.ReadAllBytesAsync(seg, Ct);
        var a = bytes.AsSpan(8 + 32, 16).ToArray();
        var b = bytes.AsSpan(8 + 48 + 32, 16).ToArray();
        a.CopyTo(bytes, 8 + 48 + 32);
        b.CopyTo(bytes, 8 + 32);
        await File.WriteAllBytesAsync(seg, bytes, Ct);

        await using var reopened = NewStore();
        for (var i = 0; i < payloads.Count; i++)
        {
            var requested = HashOf(payloads[i]);
            var other = payloads[1 - i];

            byte[]? served = null;
            var error = await Record.ExceptionAsync(async () => served = await reopened.ReadChunkAsync(requested.ToHexString()));

            error.Should().NotBeNull("a read through a misdirected index entry must fail, not succeed");
            served.Should().BeNull();

            // Today the content hash is what catches it; should the index gain its own record
            // checksums, those may catch it first, which is equally fine.
            if (error is ContentIntegrityException integrity)
            {
                integrity.Kind.Should().Be(ContentObjectKind.Chunk);
                integrity.Expected.Should().Be(requested);
                integrity.Actual.Should().Be(HashOf(other));
            }
        }
    }

    /// <summary>
    /// The same misdirection without touching index bytes: the bucket's pack file is replaced by
    /// one holding a different chunk at the same offset — a pack restored from the wrong backup.
    /// The entry is intact, so the pack checksum passes, and the index still names the original
    /// chunk.
    /// </summary>
    [Fact]
    public async Task Pack_entry_holding_another_chunk_is_rejected_with_a_content_integrity_error()
    {
        var (prefix, payloads) = PayloadsInOneBucket(2);
        var otherRoot = _root + "-donor";
        try
        {
            await using (var store = NewStore())
                await store.WriteChunkAsync(payloads[0]);

            await using (var donor = NewStore(otherRoot))
                await donor.WriteChunkAsync(payloads[1]);

            var pack = Path.Combine(ChunkBucketDir(_root, prefix), $"chunks{prefix}-0.pack");
            var donorPack = Path.Combine(ChunkBucketDir(otherRoot, prefix), $"chunks{prefix}-0.pack");
            File.Copy(donorPack, pack, overwrite: true);

            await using var reopened = NewStore();
            var requested = HashOf(payloads[0]);

            var act = () => reopened.ReadChunkAsync(requested.ToHexString());

            var thrown = await act.Should().ThrowAsync<ContentIntegrityException>();
            thrown.Which.Kind.Should().Be(ContentObjectKind.Chunk);
            thrown.Which.Expected.Should().Be(requested);
            thrown.Which.Actual.Should().Be(HashOf(payloads[1]));
            thrown.Which.Message.Should().Contain(requested.ToHexString());
        }
        finally
        {
            try { Directory.Delete(otherRoot, recursive: true); }
            catch { /* temp dir */ }
        }
    }

    /// <summary>
    /// File definitions are keyed by the file hash they embed, so a stored record that describes
    /// another file is detectable the same way.
    /// </summary>
    [Fact]
    public async Task File_definition_describing_another_file_is_rejected()
    {
        // Two file hashes in the same bucket, and records of identical size.
        var first = new byte[32];
        var second = new byte[32];
        Random.Shared.NextBytes(first);
        first.CopyTo(second, 0);
        second[31] ^= 0xFF;
        var firstHash = new Hash32(first);
        var secondHash = new Hash32(second);
        var chunk = HashOf([1, 2, 3]);

        byte[] RecordFor(Hash32 fileHash) => new FileDefinitionRecord { FileHash = fileHash, FileLength = 3, ChunkHashes = [chunk] }.Serialize();

        var otherRoot = _root + "-donor";
        try
        {
            await using (var store = NewStore())
                await store.WriteFileDefinitionAsync(RecordFor(firstHash));

            await using (var donor = NewStore(otherRoot))
                await donor.WriteFileDefinitionAsync(RecordFor(secondHash));

            var prefix = firstHash.ToHexString()[..3];
            var pack = Path.Combine(_root, "FileDefs", prefix[..2], $"fileDefs{prefix}-0.pack");
            var donorPack = Path.Combine(otherRoot, "FileDefs", prefix[..2], $"fileDefs{prefix}-0.pack");
            File.Copy(donorPack, pack, overwrite: true);

            await using var reopened = NewStore();
            var act = () => reopened.ReadFileDefinitionBlobAsync(firstHash);

            var thrown = await act.Should().ThrowAsync<ContentIntegrityException>();
            thrown.Which.Kind.Should().Be(ContentObjectKind.FileDefinition);
            thrown.Which.Expected.Should().Be(firstHash);
            thrown.Which.Actual.Should().Be(secondHash);
        }
        finally
        {
            try { Directory.Delete(otherRoot, recursive: true); }
            catch { /* temp dir */ }
        }
    }
}
