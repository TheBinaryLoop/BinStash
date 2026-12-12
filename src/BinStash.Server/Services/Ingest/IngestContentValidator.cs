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
    /// another file's chunks. A chunk the store cannot produce — not indexed, its pack gone, its
    /// entry corrupt or holding other bytes — is reported in
    /// <see cref="FileDefinitionCheck.MissingChunks"/>; the caller decides with
    /// <see cref="LostChunkTriage"/> whether that is the client's fault or the store's.
    /// </remarks>
    public static async Task<string?> ValidateFileDefinitionAsync(
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        Hash32 fileHash,
        long fileLength,
        IReadOnlyList<Hash32> chunks,
        CancellationToken ct = default)
        => (await CheckFileDefinitionAsync(chunkStoreService, store, fileHash, fileLength, chunks, ct).ConfigureAwait(false)).Error;

    /// <summary>
    /// <see cref="ValidateFileDefinitionAsync"/>, also reporting every chunk of the definition
    /// that the store could not produce.
    /// </summary>
    /// <remarks>
    /// A missing chunk is a client error only if the client could have known: when the catalogue
    /// lists the chunk, the store lost it, and the caller must tell the two apart (see
    /// <see cref="LostChunkTriage"/>). All of a definition's chunks are still read once one is
    /// missing, so a single round trip reports all of them.
    /// </remarks>
    public static async Task<FileDefinitionCheck> CheckFileDefinitionAsync(
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        Hash32 fileHash,
        long fileLength,
        IReadOnlyList<Hash32> chunks,
        CancellationToken ct = default)
    {
        var fileHex = fileHash.ToHexString();

        if (fileLength < 0)
            return FileDefinitionCheck.Invalid($"File definition {fileHex} has a negative length ({fileLength}).");

        if (chunks.Count == 0 && fileLength != 0)
            return FileDefinitionCheck.Invalid($"File definition {fileHex} declares {fileLength} bytes but lists no chunks.");

        if (chunks.Count > 0 && fileLength == 0)
            return FileDefinitionCheck.Invalid($"File definition {fileHex} is empty but lists {chunks.Count} chunk(s).");

        using var verifier = new FileContentVerifier(fileHash, fileLength);

        var inFlight = new Queue<(Hash32 Hash, Task<ChunkRead> Read)>(ReadAhead);
        var next = 0;
        List<MissingChunk>? missing = null;

        while (next < chunks.Count && inFlight.Count < ReadAhead)
            inFlight.Enqueue((chunks[next], ReadChunkAsync(chunkStoreService, store, chunks[next++])));

        while (inFlight.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            var (hash, read) = inFlight.Dequeue();
            var result = await read.ConfigureAwait(false);

            if (result.Data is null)
            {
                // Keep going: the rest of the list is read only to find the other missing chunks.
                missing ??= [];
                if (!missing.Exists(m => m.Hash == hash))
                    missing.Add(new MissingChunk(hash, result.NotIndexed));
            }
            else if (missing is null)
            {
                verifier.Append(result.Data);

                // Fail fast on an over-long list rather than reading the rest of it.
                if (verifier.BytesSeen > fileLength)
                {
                    await DrainAsync(inFlight).ConfigureAwait(false);
                    return FileDefinitionCheck.Invalid($"File definition {fileHex} declares {fileLength} bytes but its chunks add up to more.");
                }
            }

            if (next < chunks.Count)
                inFlight.Enqueue((chunks[next], ReadChunkAsync(chunkStoreService, store, chunks[next++])));
        }

        if (missing is not null)
        {
            return new FileDefinitionCheck(
                $"File definition {fileHex} references chunk {missing[0].Hash.ToHexString()}, which is not in the chunk store" +
                (missing.Count > 1 ? $" ({missing.Count} chunks of it are missing)" : "") +
                ". Upload the chunks before the file definitions that use them.",
                missing);
        }

        try
        {
            verifier.Verify();
        }
        catch (ContentIntegrityException ex)
        {
            return FileDefinitionCheck.Invalid($"File definition {fileHex} does not describe that file: {ex.Message}");
        }

        return FileDefinitionCheck.Valid;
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
    /// Replaces a stored file definition that <see cref="ValidateStoredFileDefinitionAsync"/> found
    /// invalid with <paramref name="validatedBlob"/>, which the caller has validated for the same
    /// file.
    /// </summary>
    /// <remarks>
    /// Before the store could replace an entry, such a definition could not be healed by any
    /// upload (F14): every publish of the file failed. Now the validated definition is stored as a
    /// fresh entry and the index repointed to it; the store still refuses to replace anything
    /// without this proof.
    /// </remarks>
    /// <returns><c>null</c> when replaced; otherwise a client-facing reason it could not be.</returns>
    public static async Task<string?> TryReplaceStoredFileDefinitionAsync(
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        Hash32 fileHash,
        ReadOnlyMemory<byte> validatedBlob,
        string storedError,
        ILogger logger)
    {
        try
        {
            await chunkStoreService.ReplaceFileDefinitionAsync(store, validatedBlob, storedError).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            logger.LogError(
                "INTEGRITY FAILURE in chunk store {ChunkStoreName} ({ChunkStoreId}): the stored file definition {FileHash} is invalid " +
                "and this backend cannot replace it: {Reason}",
                store.Name, store.Id, fileHash.ToHexString(), storedError);
            return $"The chunk store already holds an invalid file definition for {fileHash.ToHexString()} and cannot replace it; " +
                   "an administrator must repair the store.";
        }

        logger.LogWarning(
            "INTEGRITY REPAIR in chunk store {ChunkStoreName} ({ChunkStoreId}): the stored file definition {FileHash} was invalid ({Reason}); " +
            "it was replaced by the validated definition just uploaded",
            store.Name, store.Id, fileHash.ToHexString(), storedError);
        return null;
    }

    /// <summary>
    /// Whether a stored definition's length is the "unknown" marker rather than a length:
    /// BinStash.StoreMigration writes 0 for legacy definitions whose catalogue row was missing.
    /// A genuinely empty file has no chunks, so 0 with chunks is unambiguous.
    /// </summary>
    public static bool IsLegacyUnknownLength(long fileLength, int chunkCount) => fileLength == 0 && chunkCount > 0;

    /// <summary>A chunk read: the bytes, or why there are none.</summary>
    private readonly record struct ChunkRead(byte[]? Data, bool NotIndexed);

    private static async Task<ChunkRead> ReadChunkAsync(IChunkStoreService chunkStoreService, ChunkStore store, Hash32 hash)
    {
        try
        {
            var data = await chunkStoreService.RetrieveChunkAsync(store, hash.ToHexString()).ConfigureAwait(false);
            return new ChunkRead(data, NotIndexed: data is null);
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            // The store's index has no entry for the hash: the bytes are not there, and an upload
            // of them is stored as new.
            return new ChunkRead(null, NotIndexed: true);
        }
        catch (IncompleteIndexException)
        {
            // The bucket's index is incomplete right now, so the chunk may well be stored. Asking
            // the client for it costs one upload (stored again as a second copy) and lets the
            // publish go through; refusing would block every publish that touches the bucket
            // until a rebuild.
            return new ChunkRead(null, NotIndexed: true);
        }
        catch (Exception ex) when (StoredContentCheck.IsDamage(ex))
        {
            // Indexed, but the entry cannot produce the chunk: its pack is gone, the entry is
            // corrupt, or it holds another chunk's bytes. A re-upload of the chunk stores a fresh
            // copy and repoints the index (the store never keeps a damaged entry over an upload),
            // so this is as repairable as a chunk that is not indexed at all.
            return new ChunkRead(null, NotIndexed: false);
        }
    }

    private static async Task DrainAsync(Queue<(Hash32 Hash, Task<ChunkRead> Read)> inFlight)
    {
        while (inFlight.Count > 0)
        {
            try { await inFlight.Dequeue().Read.ConfigureAwait(false); }
            catch { /* abandoned read; the validation already failed */ }
        }
    }
}
