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
using BinStash.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Services.Ingest;

/// <summary>A chunk a file definition names that the store could not produce.</summary>
/// <param name="NotIndexed">
/// The store's index has no entry for it. Only then does uploading it again put the bytes back;
/// otherwise the index still points at data that is gone, and an upload is deduplicated against it.
/// </param>
internal readonly record struct MissingChunk(Hash32 Hash, bool NotIndexed);

/// <summary>The outcome of <see cref="IngestContentValidator.CheckFileDefinitionAsync"/>.</summary>
/// <param name="Error">A client-facing reason the definition was not accepted; <c>null</c> when valid.</param>
/// <param name="MissingChunks">The chunks the store could not produce; empty unless that is the reason.</param>
internal sealed record FileDefinitionCheck(string? Error, IReadOnlyList<MissingChunk> MissingChunks)
{
    public static readonly FileDefinitionCheck Valid = new(null, []);

    public static FileDefinitionCheck Invalid(string error) => new(error, []);
}

/// <summary>
/// Decides who is at fault for a file definition that names chunks the store does not have.
/// </summary>
/// <remarks>
/// <para>
/// Clients learn which chunks to upload from the catalogue (<c>chunks/missing</c> asks the
/// database, not the store), so a chunk the catalogue does not list is one the client was told to
/// upload and did not: a client error, as before. A chunk the catalogue <i>does</i> list was lost by
/// the store after it was catalogued (F13 in docs/data-integrity-assessment.md); the client did
/// nothing wrong and cannot fix it by trying again, because the next <c>chunks/missing</c> would
/// skip it the same way.
/// </para>
/// <para>
/// For a lost chunk whose index entry is gone, the catalogue row is the only thing standing
/// between the client and a repair: it is deleted here, so <c>chunks/missing</c> reports the chunk
/// again and the client's upload stores it as new. A chunk that is still indexed but whose data is
/// gone keeps its row — an upload would be deduplicated against the dead entry and repair nothing
/// (F14), so that needs an administrator.
/// </para>
/// <para>
/// The store is not asked on every <c>chunks/missing</c> query instead: the only way to know a
/// chunk is there without an index-only lookup (which the pack layer does not offer) is to read it,
/// and that would read back every already-stored chunk of every release on every publish. The
/// definition check already reads each chunk of each new definition, so it finds lost chunks at no
/// extra cost.
/// </para>
/// </remarks>
internal static class LostChunkTriage
{
    /// <summary>How many hashes go into one <c>IN (...)</c> predicate.</summary>
    private const int QueryBatchSize = 2000;

    /// <summary>
    /// Splits <paramref name="missing"/> by whether the catalogue lists the chunk. For catalogued
    /// chunks the store lost, logs an integrity error and removes the stale catalogue rows of those
    /// that a re-upload can repair; the removal is saved before this returns.
    /// </summary>
    /// <returns>
    /// <c>null</c> when the catalogue lists none of them — the client simply did not upload them;
    /// otherwise what was lost.
    /// </returns>
    public static async Task<LostChunks?> TriageAsync(
        BinStashDbContext db,
        ChunkStore store,
        IReadOnlyCollection<MissingChunk> missing,
        Guid ingestSessionId,
        Guid repositoryId,
        ILogger logger,
        CancellationToken ct = default)
    {
        if (missing.Count == 0)
            return null;

        var byHash = new Dictionary<Hash32, MissingChunk>();
        foreach (var chunk in missing)
            byHash.TryAdd(chunk.Hash, chunk);

        var rows = new List<Chunk>();
        foreach (var batch in byHash.Keys.Chunk(QueryBatchSize))
        {
            rows.AddRange(await db.Chunks
                .Where(c => c.ChunkStoreId == store.Id && batch.Contains(c.Checksum))
                .ToListAsync(ct));
        }

        if (rows.Count == 0)
            return null;

        var reuploadable = rows.Where(r => byHash[r.Checksum].NotIndexed).ToList();
        var unrecoverable = rows.Where(r => !byHash[r.Checksum].NotIndexed).Select(r => r.Checksum).ToList();

        logger.LogError(
            "INTEGRITY FAILURE in chunk store {ChunkStoreName} ({ChunkStoreId}): {LostCount} chunk(s) listed in the catalogue are missing " +
            "from the store, found while validating file definitions of ingest session {IngestSessionId} (repository {RepositoryId}). " +
            "{ReuploadableCount} are no longer indexed; their catalogue rows are removed so the client re-uploads them: {ReuploadableChunks}. " +
            "{UnrecoverableCount} are still indexed but their data is gone and need an administrator: {UnrecoverableChunks}.",
            store.Name, store.Id, rows.Count, ingestSessionId, repositoryId,
            reuploadable.Count, Describe(reuploadable.Select(r => r.Checksum)),
            unrecoverable.Count, Describe(unrecoverable));

        if (reuploadable.Count > 0)
        {
            db.Chunks.RemoveRange(reuploadable);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // Another session (a build matrix publishing the same content) found the same lost
                // chunk and removed its row first. Gone is what both wanted.
                foreach (var entry in ex.Entries)
                    entry.State = EntityState.Detached;
                await db.SaveChangesAsync(ct);
            }
        }

        return new LostChunks(reuploadable.Select(r => r.Checksum).ToList(), unrecoverable);
    }

    private static string Describe(IEnumerable<Hash32> hashes)
    {
        var list = hashes.Select(h => h.ToHexString()).ToList();
        return list.Count switch
        {
            0 => "none",
            <= 20 => string.Join(", ", list),
            _ => string.Join(", ", list.Take(20)) + $", … ({list.Count - 20} more)"
        };
    }
}

/// <summary>Catalogued chunks the store lost.</summary>
/// <param name="Reuploadable">Rows removed; uploading the chunk again repairs it.</param>
/// <param name="Unrecoverable">Still indexed with their data gone; rows kept, an administrator must repair the store.</param>
internal sealed record LostChunks(IReadOnlyList<Hash32> Reuploadable, IReadOnlyList<Hash32> Unrecoverable)
{
    /// <summary>
    /// gRPC trailer (and REST problem extension) listing re-uploadable lost chunks, lowercase hex,
    /// comma-separated. Its presence on a <c>DATA_LOSS</c> status is what tells a client that
    /// uploading the chunks again and retrying will succeed.
    /// </summary>
    public const string TrailerKey = "binstash-lost-chunks";

    /// <summary>At most this many hashes are listed; the client re-asks <c>chunks/missing</c> anyway.</summary>
    public const int MaxListed = 64;

    public bool CanBeRepairedByUpload => Unrecoverable.Count == 0;

    public string ListedHex() => string.Join(',', Reuploadable.Take(MaxListed).Select(h => h.ToHexString()));

    public string Describe()
        => CanBeRepairedByUpload
            ? $"{Reuploadable.Count} chunk(s) this definition needs were lost by the server's chunk store (for example " +
              $"{Reuploadable[0].ToHexString()}). This is a server-side fault, not a client error; it has been logged. " +
              "The chunks are now reported as missing again: upload them and retry."
            : $"{Unrecoverable.Count} chunk(s) this definition needs are listed by the server but their stored data is gone " +
              $"(for example {Unrecoverable[0].ToHexString()}). This is a server-side fault that an upload cannot repair; " +
              "it has been logged and an administrator must repair the chunk store.";
}
