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
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Services.ChunkStores;

namespace BinStash.Server.Services.Ingest;

/// <summary>
/// Checks client-supplied ingest content before anything is stored or catalogued.
/// </summary>
/// <remarks>
/// The store is content-addressed and deduplicated, and the first writer of an address wins for
/// good: once a chunk or file definition is recorded under a hash, every later release that names
/// that hash gets those bytes. So whatever an ingest path accepts must actually be what its hash
/// says. A client — buggy or hostile — that is believed on its word can poison dedup for every
/// later release on the store.
/// </remarks>
internal static class IngestContentValidator
{
    /// <summary>How many chunk reads run ahead while a file is reassembled for verification.</summary>
    private const int ReadAhead = 16;

    /// <summary>BLAKE3 of <paramref name="data"/>, the address a chunk is stored under.</summary>
    public static Hash32 HashChunk(ReadOnlySpan<byte> data) => new(Blake3.Hasher.Hash(data).AsSpan());

    /// <summary>
    /// Validates a file definition against the store: every chunk it names must be stored, and
    /// the chunks, concatenated in order, must be exactly <paramref name="fileLength"/> bytes that
    /// hash to <paramref name="fileHash"/>.
    /// </summary>
    /// <returns><c>null</c> when valid; otherwise a client-facing reason.</returns>
    /// <remarks>
    /// The full content check reads every chunk of the file back from the store. It runs only for
    /// definitions the catalogue does not have yet — the new or changed files of a release — and
    /// is the only check that proves the chunk list is right rather than merely plausible:
    /// lengths and existence can all line up for a list that is in the wrong order or names
    /// another file's chunks. A corrupt stored chunk surfaces as a
    /// <see cref="ContentIntegrityException"/>, which is a server-side fault and is not caught here.
    /// </remarks>
    public static async Task<string?> ValidateFileDefinitionAsync(
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        Hash32 fileHash,
        long fileLength,
        IReadOnlyList<Hash32> chunks,
        CancellationToken ct = default)
    {
        var fileHex = fileHash.ToHexString();

        if (fileLength < 0)
            return $"File definition {fileHex} has a negative length ({fileLength}).";

        if (chunks.Count == 0 && fileLength != 0)
            return $"File definition {fileHex} declares {fileLength} bytes but lists no chunks.";

        if (chunks.Count > 0 && fileLength == 0)
            return $"File definition {fileHex} is empty but lists {chunks.Count} chunk(s).";

        using var verifier = new FileContentVerifier(fileHash, fileLength);

        var inFlight = new Queue<(Hash32 Hash, Task<byte[]?> Read)>(ReadAhead);
        var next = 0;

        while (next < chunks.Count && inFlight.Count < ReadAhead)
            inFlight.Enqueue((chunks[next], ReadChunkOrNullAsync(chunkStoreService, store, chunks[next++])));

        while (inFlight.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            var (hash, read) = inFlight.Dequeue();
            var data = await read.ConfigureAwait(false);

            if (data is null)
            {
                // Let the reads already started finish before returning; their results no longer matter.
                await DrainAsync(inFlight).ConfigureAwait(false);
                return $"File definition {fileHex} references chunk {hash.ToHexString()}, which is not in the chunk store. " +
                       "Upload the chunks before the file definitions that use them.";
            }

            verifier.Append(data);

            // Fail fast on an over-long list rather than reading the rest of it.
            if (verifier.BytesSeen > fileLength)
            {
                await DrainAsync(inFlight).ConfigureAwait(false);
                return $"File definition {fileHex} declares {fileLength} bytes but its chunks add up to more.";
            }

            if (next < chunks.Count)
                inFlight.Enqueue((chunks[next], ReadChunkOrNullAsync(chunkStoreService, store, chunks[next++])));
        }

        try
        {
            verifier.Verify();
        }
        catch (ContentIntegrityException ex)
        {
            return $"File definition {fileHex} does not describe that file: {ex.Message}";
        }

        return null;
    }

    /// <summary>
    /// After a file-definition write reported the blob as already stored, checks that what is
    /// stored is valid too.
    /// </summary>
    /// <remarks>
    /// A store write that finds the address taken keeps the existing blob, so a definition stored
    /// before validation existed — or one stored by an earlier, crashed request — would otherwise
    /// be adopted unchecked just because a correct upload arrived for the same file. Identical
    /// bytes need no second look. Different bytes can be legitimate (another chunker setting
    /// produces another valid chunk list for the same file), so the stored one is validated on its
    /// own merits.
    /// </remarks>
    /// <returns><c>null</c> when the stored definition is acceptable; otherwise the reason it is not.</returns>
    public static async Task<string?> ValidateStoredFileDefinitionAsync(
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        Hash32 fileHash,
        ReadOnlyMemory<byte> validatedBlob,
        CancellationToken ct = default)
    {
        var stored = await chunkStoreService.RetrieveFileDefinitionAsync(store, fileHash.ToHexString()).ConfigureAwait(false);
        if (stored is null)
            return $"File definition {fileHash.ToHexString()} was reported as stored but cannot be read back.";

        if (stored.AsSpan().SequenceEqual(validatedBlob.Span))
            return null;

        var record = FileDefinitionRecord.Deserialize(stored);

        // A legacy definition converted without its length still has to reassemble to the file;
        // its length is then the one just validated for the same file hash.
        var length = IsLegacyUnknownLength(record.FileLength, record.ChunkHashes.Count)
            ? FileDefinitionRecord.Deserialize(validatedBlob.Span).FileLength
            : record.FileLength;

        return await ValidateFileDefinitionAsync(chunkStoreService, store, record.FileHash, length, record.ChunkHashes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a stored definition's length is the "unknown" marker rather than a length:
    /// BinStash.StoreMigration writes 0 for legacy definitions whose catalogue row was missing.
    /// A genuinely empty file has no chunks, so 0 with chunks is unambiguous.
    /// </summary>
    public static bool IsLegacyUnknownLength(long fileLength, int chunkCount) => fileLength == 0 && chunkCount > 0;

    private static async Task<byte[]?> ReadChunkOrNullAsync(IChunkStoreService chunkStoreService, ChunkStore store, Hash32 hash)
    {
        try
        {
            return await chunkStoreService.RetrieveChunkAsync(store, hash.ToHexString()).ConfigureAwait(false);
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task DrainAsync(Queue<(Hash32 Hash, Task<byte[]?> Read)> inFlight)
    {
        while (inFlight.Count > 0)
        {
            try { await inFlight.Dequeue().Read.ConfigureAwait(false); }
            catch { /* abandoned read; the validation already failed */ }
        }
    }
}
