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
using BinStash.Core.Compression;
using BinStash.Core.Ingestion;
using BinStash.Core.Serialization.Utils;
using FluentAssertions;
using ZstdNet;

namespace BinStash.Core.Tests.Ingestion;

/// <summary>
/// The file-definition batch wire format, including the empty-chunk-list case that used to drop
/// batches of only empty files, and compatibility in both directions with the encoder and decoder
/// that shipped before the fix.
/// </summary>
public class FileDefinitionBatchCodecSpecs
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Hash32 EmptyFileHash = new(Blake3.Hasher.Hash([]).AsSpan());

    private static Hash32 RandomHash()
    {
        var bytes = new byte[32];
        Random.Shared.NextBytes(bytes);
        return new Hash32(bytes);
    }

    private static KeyValuePair<Hash32, (List<Hash32> Chunks, long Length)> Def(Hash32 file, long length, params Hash32[] chunks)
        => new(file, (chunks.ToList(), length));

    /// <summary>Byte-for-byte the encoder of the CLI before the fix (BinStashGrpcClient / BinStashApiClient).</summary>
    private static async Task<byte[]> LegacyEncodeAsync(KeyValuePair<Hash32, (List<Hash32> Chunks, long Length)>[] batch)
    {
        var hashes = batch.SelectMany(x => x.Value.Chunks).Distinct().ToList();
        var index = hashes.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);

        using var ms = new MemoryStream();
        await using (var compression = new CompressionStream(ms))
        {
            await compression.WriteAsync(ChecksumCompressor.TransposeCompress(hashes.Select(h => h.GetBytes()).ToList()));
            await VarIntUtils.WriteVarIntAsync(compression, batch.Length);
            foreach (var (fileHash, (chunks, length)) in batch)
            {
                await compression.WriteAsync(fileHash.GetBytes());
                await VarIntUtils.WriteVarIntAsync(compression, length);
                await VarIntUtils.WriteVarIntAsync(compression, chunks.Count);
                foreach (var chunk in chunks)
                    await VarIntUtils.WriteVarIntAsync(compression, index[chunk]);
            }
        }

        return ms.ToArray();
    }

    /// <summary>The decoder of the server before the fix (IngestGrpcService.DecodeFileDefinitionsBatchAsync).</summary>
    private static async Task<Dictionary<Hash32, (List<Hash32> Chunks, long Length)>> LegacyDecodeAsync(byte[] payload)
    {
        var result = new Dictionary<Hash32, (List<Hash32> Chunks, long Length)>();
        await using var payloadStream = new MemoryStream(payload, writable: false);
        await using var decompression = new DecompressionStream(payloadStream);
        using var reader = new BinaryReader(decompression, System.Text.Encoding.UTF8, leaveOpen: true);

        var chunkHashes = await ChecksumCompressor.TransposeDecompressHashesAsync(decompression);
        var batchCount = await VarIntUtils.ReadVarIntAsync<int>(decompression);
        for (var i = 0; i < batchCount; i++)
        {
            var fileHash = new Hash32(reader.ReadBytes(32));
            var length = await VarIntUtils.ReadVarIntAsync<long>(decompression);
            var chunkCount = await VarIntUtils.ReadVarIntAsync<int>(decompression);
            var chunks = new List<Hash32>();
            for (var j = 0; j < chunkCount; j++)
                chunks.Add(chunkHashes[await VarIntUtils.ReadVarIntAsync<int>(decompression)]);
            result[fileHash] = (chunks, length);
        }

        return result;
    }

    private static async Task<Dictionary<Hash32, (List<Hash32> Chunks, long Length)>> DecodeAsync(byte[] payload)
        => await FileDefinitionBatchCodec.DecodeAsync(new MemoryStream(payload, writable: false), Ct);

    [Fact]
    public async Task A_batch_with_chunks_round_trips()
    {
        var a = RandomHash();
        var b = RandomHash();
        var batch = new[] { Def(RandomHash(), 300, a, b, a), Def(RandomHash(), 100, b) };

        var decoded = await DecodeAsync(await FileDefinitionBatchCodec.EncodeAsync(batch, Ct));

        decoded.Should().HaveCount(2);
        foreach (var (file, (chunks, length)) in batch)
        {
            decoded[file].Length.Should().Be(length);
            decoded[file].Chunks.Should().Equal(chunks);
        }
    }

    [Fact]
    public async Task A_batch_of_only_empty_files_round_trips()
    {
        var batch = new[] { Def(EmptyFileHash, 0) };

        var decoded = await DecodeAsync(await FileDefinitionBatchCodec.EncodeAsync(batch, Ct));

        decoded.Should().ContainSingle();
        decoded[EmptyFileHash].Length.Should().Be(0);
        decoded[EmptyFileHash].Chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_batch_round_trips()
    {
        var decoded = await DecodeAsync(await FileDefinitionBatchCodec.EncodeAsync([], Ct));

        decoded.Should().BeEmpty();
    }

    [Fact]
    public async Task An_older_client_batch_of_only_empty_files_is_no_longer_dropped()
    {
        var batch = new[] { Def(EmptyFileHash, 0), Def(RandomHash(), 0) };
        var legacyPayload = await LegacyEncodeAsync(batch);

        // The bug, as it was: the old decoder reads nothing from this payload.
        (await LegacyDecodeAsync(legacyPayload)).Should().BeEmpty();

        var decoded = await DecodeAsync(legacyPayload);

        decoded.Keys.Should().BeEquivalentTo(batch.Select(x => x.Key));
    }

    [Fact]
    public async Task An_older_client_empty_batch_decodes_as_empty()
    {
        var decoded = await DecodeAsync(await LegacyEncodeAsync([]));

        decoded.Should().BeEmpty();
    }

    [Fact]
    public async Task An_older_client_batch_with_chunks_decodes_unchanged()
    {
        var a = RandomHash();
        var batch = new[] { Def(RandomHash(), 10, a), Def(EmptyFileHash, 0) };

        var decoded = await DecodeAsync(await LegacyEncodeAsync(batch));

        decoded.Should().HaveCount(2);
        decoded[batch[0].Key].Chunks.Should().Equal(a);
    }

    [Fact]
    public async Task A_new_batch_of_only_empty_files_is_read_correctly_by_an_older_server()
    {
        var batch = new[] { Def(EmptyFileHash, 0), Def(RandomHash(), 0) };

        var decoded = await LegacyDecodeAsync(await FileDefinitionBatchCodec.EncodeAsync(batch, Ct));

        decoded.Keys.Should().BeEquivalentTo(batch.Select(x => x.Key));
    }

    [Fact]
    public async Task A_new_batch_with_chunks_is_byte_identical_to_the_old_encoding()
    {
        var a = RandomHash();
        var b = RandomHash();
        var batch = new[] { Def(RandomHash(), 300, a, b), Def(RandomHash(), 100, b) };

        var current = await FileDefinitionBatchCodec.EncodeAsync(batch, Ct);
        var legacy = await LegacyEncodeAsync(batch);

        current.Should().Equal(legacy, "only the empty chunk list changed on the wire");
    }

    [Fact]
    public async Task A_truncated_batch_is_invalid_data()
    {
        var a = RandomHash();
        var full = await FileDefinitionBatchCodec.EncodeAsync([Def(RandomHash(), 10, a)], Ct);

        // Re-compress a truncated decompressed body, so the failure is in the batch, not in zstd.
        using var decompressed = new MemoryStream();
        await using (var d = new DecompressionStream(new MemoryStream(full)))
            await d.CopyToAsync(decompressed, Ct);
        var truncatedBody = decompressed.ToArray()[..^20];
        using var recompressed = new MemoryStream();
        await using (var c = new CompressionStream(recompressed))
            await c.WriteAsync(truncatedBody, Ct);

        var act = () => DecodeAsync(recompressed.ToArray());

        await act.Should().ThrowAsync<Exception>().Where(e => e is InvalidDataException || e is EndOfStreamException);
    }

    [Fact]
    public async Task An_out_of_range_chunk_index_is_invalid_data()
    {
        using var body = new MemoryStream();
        await VarIntUtils.WriteVarIntAsync(body, 0, Ct);           // no chunk hashes
        await VarIntUtils.WriteVarIntAsync(body, 1, Ct);           // one file
        await body.WriteAsync(RandomHash().GetBytes(), Ct);
        await VarIntUtils.WriteVarIntAsync(body, 10L, Ct);
        await VarIntUtils.WriteVarIntAsync(body, 1, Ct);           // one chunk ...
        await VarIntUtils.WriteVarIntAsync(body, 0, Ct);           // ... at an index that does not exist
        using var compressed = new MemoryStream();
        await using (var c = new CompressionStream(compressed))
            await c.WriteAsync(body.ToArray(), Ct);

        var act = () => DecodeAsync(compressed.ToArray());

        await act.Should().ThrowAsync<InvalidDataException>();
    }
}
