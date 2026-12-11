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

using System.Collections.Concurrent;
using System.Diagnostics;
using BinStash.Contracts.Hashing;
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Services.ChunkStores;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Services.Ingest;

/// <summary>
/// Keeps the catalogue's "already stored" answers honest during ingest negotiation.
/// </summary>
/// <remarks>
/// <para>
/// Clients upload only what <c>files/missing</c> and <c>chunks/missing</c> report, and both used to
/// answer from the catalogue alone. Once the store lost or damaged an object the catalogue still
/// lists (F13 in docs/data-integrity-assessment.md), every later publish skipped it and finalize
/// committed releases that could not be downloaded — for an unchanged file the CLI does not even
/// chunk it, so nothing downstream ever looked at its chunks again.
/// </para>
/// <para>
/// The checks here are deliberately cheap: file definitions are read (they are small, and
/// finalize reads them all anyway), chunks only ever go through the index
/// (<see cref="IChunkStoreService.FindChunksNotStoredAsync"/> — no chunk bytes are read). Damage
/// inside a chunk entry is not visible this way; it is found when the chunk is read (download,
/// definition validation, the verify job), and the read path removes the row then, which makes
/// the next publish re-upload it through the checks below.
/// </para>
/// </remarks>
internal static class StoredContentCheck
{
    /// <summary>
    /// Definition reads in flight. Each read of a bucket not in the handler cache opens that bucket
    /// (loads its index, validates its append-pack tail), which is I/O-bound, so this is well above
    /// the core count.
    /// </summary>
    private static readonly int ReadConcurrency = Math.Clamp(Environment.ProcessorCount * 4, 16, 64);
    private const int QueryBatchSize = 2000;

    /// <summary>
    /// Of the catalogued file definitions a client is about to be told it need not upload, the ones
    /// it must send again after all: the definition itself cannot be read, or one of its chunks has
    /// no catalogue row or is not in the store. Rows of objects found missing or damaged are removed
    /// as a side effect, so the follow-up <c>chunks/missing</c> and uploads treat them as new.
    /// </summary>
    public static async Task<IReadOnlyCollection<Hash32>> FindCataloguedFilesToResendAsync(
        BinStashDbContext db,
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        IReadOnlyCollection<Hash32> catalogued,
        ILogger logger,
        CancellationToken ct = default)
    {
        if (catalogued.Count == 0)
            return [];

        var sw = Stopwatch.StartNew();
        var chunksByFile = new ConcurrentDictionary<Hash32, IReadOnlyList<Hash32>>();
        var unreadable = new ConcurrentDictionary<Hash32, string>();

        using (var throttler = new SemaphoreSlim(ReadConcurrency))
        {
            await Task.WhenAll(catalogued.Distinct().Select(async fileHash =>
            {
                await throttler.WaitAsync(ct);
                try
                {
                    var blob = await chunkStoreService.RetrieveFileDefinitionAsync(store, fileHash.ToHexString());
                    if (blob is null)
                        unreadable[fileHash] = "not stored";
                    else
                        chunksByFile[fileHash] = FileDefinitionRecord.Deserialize(blob).ChunkHashes;
                }
                catch (Exception ex) when (IsDamage(ex))
                {
                    unreadable[fileHash] = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    throttler.Release();
                }
            }));
        }

        var definitionsRead = sw.Elapsed;

        var allChunks = chunksByFile.Values.SelectMany(static c => c).ToHashSet();
        var rowless = await FindRowlessChunksAsync(db, store.Id, allChunks, ct);
        var catalogueChecked = sw.Elapsed;

        var notStored = (await chunkStoreService.FindChunksNotStoredAsync(store, allChunks.Where(c => !rowless.Contains(c)).ToList(), ct)).ToHashSet();

        if (unreadable.Count > 0)
        {
            logger.LogError(
                "INTEGRITY FAILURE in chunk store {ChunkStoreName} ({ChunkStoreId}): {Count} catalogued file definition(s) cannot be read from the store; " +
                "their catalogue rows are removed so the client uploads them again: {Definitions}",
                store.Name, store.Id, unreadable.Count, Describe(unreadable.Select(kv => $"{kv.Key.ToHexString()} ({kv.Value})")));
            await CatalogueRows.ForgetFileDefinitionsAsync(db, store.Id, unreadable.Keys.ToList(), ct);
        }

        if (notStored.Count > 0)
            await ForgetLostChunksAsync(db, store, notStored, "while checking the file definitions a client was about to skip", logger, ct);

        var bad = new HashSet<Hash32>(rowless);
        bad.UnionWith(notStored);

        var resend = new HashSet<Hash32>(unreadable.Keys);
        if (bad.Count > 0)
        {
            foreach (var (fileHash, chunks) in chunksByFile)
            {
                if (chunks.Any(bad.Contains))
                    resend.Add(fileHash);
            }
        }

        if (rowless.Count > 0)
        {
            logger.LogWarning(
                "Chunk store {ChunkStoreName} ({ChunkStoreId}): {Count} chunk(s) of catalogued file definitions have no catalogue row " +
                "(removed after a failed read, or quarantined by GC); {Files} file definition(s) are reported missing so the client re-sends them",
                store.Name, store.Id, rowless.Count, resend.Count);
        }

        logger.LogInformation(
            "Checked {Definitions} catalogued file definition(s) with {Chunks} distinct chunk(s) against chunk store {ChunkStoreName} in {TotalMs} ms " +
            "(definitions {ReadMs} ms, catalogue {CatalogueMs} ms, index {IndexMs} ms); {Resend} must be re-sent",
            catalogued.Count, allChunks.Count, store.Name, sw.ElapsedMilliseconds,
            (long)definitionsRead.TotalMilliseconds, (long)(catalogueChecked - definitionsRead).TotalMilliseconds,
            (long)(sw.Elapsed - catalogueChecked).TotalMilliseconds, resend.Count);

        return resend;
    }

    /// <summary>
    /// Of the catalogued chunks a client is about to be told it need not upload, the ones the store
    /// cannot serve (index only). Their rows are removed, so the upload that follows stores them.
    /// </summary>
    public static async Task<IReadOnlyCollection<Hash32>> FindCataloguedChunksNotStoredAsync(
        BinStashDbContext db,
        IChunkStoreService chunkStoreService,
        ChunkStore store,
        IReadOnlyCollection<Hash32> catalogued,
        string context,
        ILogger logger,
        CancellationToken ct = default)
    {
        if (catalogued.Count == 0)
            return [];

        var sw = Stopwatch.StartNew();
        var notStored = await chunkStoreService.FindChunksNotStoredAsync(store, catalogued, ct);
        if (notStored.Count > 0)
            await ForgetLostChunksAsync(db, store, notStored, context, logger, ct);

        logger.LogInformation("Index-checked {Chunks} catalogued chunk(s) in chunk store {ChunkStoreName} {Context} in {Ms} ms; {NotStored} not stored",
            catalogued.Count, store.Name, context, sw.ElapsedMilliseconds, notStored.Count);

        return notStored;
    }

    private static async Task ForgetLostChunksAsync(BinStashDbContext db, ChunkStore store, IReadOnlyCollection<Hash32> lost, string context, ILogger logger, CancellationToken ct)
    {
        logger.LogError(
            "INTEGRITY FAILURE in chunk store {ChunkStoreName} ({ChunkStoreId}): {Count} chunk(s) listed in the catalogue are not in the store, " +
            "found {Context}; their catalogue rows are removed so the next upload stores them again: {Chunks}",
            store.Name, store.Id, lost.Count, context, Describe(lost.Select(static h => h.ToHexString())));
        await CatalogueRows.ForgetChunksAsync(db, store.Id, lost, ct);
    }

    private static async Task<HashSet<Hash32>> FindRowlessChunksAsync(BinStashDbContext db, Guid chunkStoreId, IReadOnlyCollection<Hash32> hashes, CancellationToken ct)
    {
        var rowless = new HashSet<Hash32>();
        foreach (var batch in hashes.Chunk(QueryBatchSize))
        {
            var present = await db.Chunks
                .Where(c => c.ChunkStoreId == chunkStoreId && batch.Contains(c.Checksum))
                .Select(c => c.Checksum)
                .ToHashSetAsync(ct);

            foreach (var hash in batch)
            {
                if (!present.Contains(hash))
                    rowless.Add(hash);
            }
        }

        return rowless;
    }

    /// <summary>
    /// Whether a failed read of a stored object means the object is gone or damaged, as opposed to
    /// the store being temporarily unreadable (a sharing violation, a device error), which must
    /// never cost a catalogue row.
    /// </summary>
    internal static bool IsDamage(Exception ex)
        => ex is System.Collections.Generic.KeyNotFoundException
            or FileNotFoundException
            or DirectoryNotFoundException
            or EndOfStreamException
            or InvalidDataException
            or NotSupportedException
            or FormatException
            or ContentIntegrityException;

    private static string Describe(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 20
            ? string.Join(", ", list)
            : string.Join(", ", list.Take(20)) + $", … ({list.Count - 20} more)";
    }
}
