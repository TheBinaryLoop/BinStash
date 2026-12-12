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
using BinStash.Core.Serialization.Utils;
using ZstdNet;

namespace BinStash.Core.Ingestion;

/// <summary>
/// The wire format of a batch of file definitions, as uploaded over gRPC (<c>UploadFileDefinitions</c>)
/// and REST (<c>files/batch</c>). One place for the CLI's encoder and the server's decoder.
/// </summary>
/// <remarks>
/// <para>
/// Layout, zstd-compressed as a whole:
/// <c>[chunk hash list][varint fileCount]</c> then per file
/// <c>[32-byte file hash][varint length][varint chunkCount][varint chunkIndex]*</c>, where each
/// chunk index points into the chunk hash list.
/// </para>
/// <para>
/// <b>The empty chunk hash list.</b> <see cref="ChecksumCompressor.TransposeCompress"/> encodes an
/// empty list as two zero bytes, but its decoder consumes only the first (the count). Inside a
/// batch the second zero was then read as the file count, so a batch made only of empty files
/// (which name no chunks) decoded as an empty batch and was silently dropped.
/// <see cref="ChecksumCompressor.TransposeCompress"/> itself is not changed: the same encoding is
/// part of the on-disk file-definition and release-definition formats. Instead:
/// </para>
/// <list type="bullet">
///   <item>the encoder writes an empty list as the single byte its count decodes from, which every
///         decoder — including older servers — reads correctly;</item>
///   <item>the decoder also accepts the two-byte form older clients send: after an empty list, a
///         zero is the stray second byte when more data follows it, and the file count only when
///         it is the last byte of the payload (an empty batch either way).</item>
/// </list>
/// </remarks>
public static class FileDefinitionBatchCodec
{
    /// <summary>Encodes and compresses one batch.</summary>
    public static async Task<byte[]> EncodeAsync(
        IReadOnlyCollection<KeyValuePair<Hash32, (List<Hash32> Chunks, long Length)>> batch,
        CancellationToken ct = default)
    {
        var hashes = batch.SelectMany(x => x.Value.Chunks).Distinct().ToList();

        var indexMap = new Dictionary<Hash32, int>(hashes.Count);
        for (var i = 0; i < hashes.Count; i++)
            indexMap[hashes[i]] = i;

        using var ms = new MemoryStream();
        await using (var compression = new CompressionStream(ms))
        {
            if (hashes.Count == 0)
                await VarIntUtils.WriteVarIntAsync(compression, 0, ct).ConfigureAwait(false);
            else
                await compression.WriteAsync(ChecksumCompressor.TransposeCompress(hashes.Select(x => x.GetBytes()).ToList()), ct).ConfigureAwait(false);

            await VarIntUtils.WriteVarIntAsync(compression, batch.Count, ct).ConfigureAwait(false);

            foreach (var (fileHash, (chunks, length)) in batch)
            {
                await compression.WriteAsync(fileHash.GetBytes(), ct).ConfigureAwait(false);
                await VarIntUtils.WriteVarIntAsync(compression, length, ct).ConfigureAwait(false);
                await VarIntUtils.WriteVarIntAsync(compression, chunks.Count, ct).ConfigureAwait(false);

                foreach (var chunk in chunks)
                    await VarIntUtils.WriteVarIntAsync(compression, indexMap[chunk], ct).ConfigureAwait(false);
            }
        } // disposing the compression stream writes the end of the frame

        return ms.ToArray();
    }

    /// <summary>Decompresses and decodes one batch.</summary>
    /// <exception cref="InvalidDataException">The payload is malformed.</exception>
    /// <remarks>
    /// Malformed input can also surface as <see cref="IOException"/>, <see cref="FormatException"/>,
    /// <see cref="OverflowException"/> or <see cref="ZstdException"/> from the layers underneath.
    /// </remarks>
    public static async Task<Dictionary<Hash32, (List<Hash32> Chunks, long Length)>> DecodeAsync(Stream compressedPayload, CancellationToken ct = default)
    {
        var result = new Dictionary<Hash32, (List<Hash32> Chunks, long Length)>();

        await using var decompression = new DecompressionStream(compressedPayload);

        var chunkHashes = await ChecksumCompressor.TransposeDecompressHashesAsync(decompression, ct).ConfigureAwait(false);

        var fileCount = await VarIntUtils.ReadVarIntAsync<int>(decompression).ConfigureAwait(false);
        if (chunkHashes.Count == 0 && fileCount == 0)
        {
            // Either the stray second byte of an older client's empty list, or a genuinely empty
            // batch. Only in the first case does anything follow it.
            fileCount = await VarIntUtils.TryReadInt32VarIntAsync(decompression, ct).ConfigureAwait(false) ?? 0;
        }

        if (fileCount < 0)
            throw new InvalidDataException("Invalid file count in file definition batch.");

        var fileHashBytes = new byte[Hash32.Size];
        for (var i = 0; i < fileCount; i++)
        {
            try
            {
                await decompression.ReadExactlyAsync(fileHashBytes, ct).ConfigureAwait(false);
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException("Truncated file checksum in file definition batch.", ex);
            }

            var fileHash = new Hash32(fileHashBytes);
            var length = await VarIntUtils.ReadVarIntAsync<long>(decompression).ConfigureAwait(false);
            var chunkCount = await VarIntUtils.ReadVarIntAsync<int>(decompression).ConfigureAwait(false);
            if (chunkCount < 0)
                throw new InvalidDataException("Invalid chunk count in file definition batch.");

            // Capacity is capped: the count is client-supplied and only bounded by the payload.
            var chunks = new List<Hash32>(Math.Min(chunkCount, 4096));
            for (var j = 0; j < chunkCount; j++)
            {
                var chunkIndex = await VarIntUtils.ReadVarIntAsync<int>(decompression).ConfigureAwait(false);
                if (chunkIndex < 0 || chunkIndex >= chunkHashes.Count)
                    throw new InvalidDataException("Invalid chunk index in file definition batch.");

                chunks.Add(chunkHashes[chunkIndex]);
            }

            result[fileHash] = (chunks, length);
        }

        return result;
    }
}
