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
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using NpgsqlTypes;

namespace BinStash.Server.Services.Ingest;

/// <summary>
/// Writes and removes catalogue rows (<see cref="Chunk"/>, <see cref="FileDefinition"/>) — the
/// database's record that the chunk store holds an object, which is what decides whether a
/// client is asked to upload it.
/// </summary>
internal static class CatalogueRows
{
    /// <summary>How many rows go into one statement; well below PostgreSQL's parameter limit.</summary>
    private const int BatchSize = 2000;

    /// <summary>
    /// Saves the context's pending changes and inserts <paramref name="rows"/>, skipping every row
    /// whose key already exists, in one transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two sessions that upload the same content (a build matrix publishing the same files) both
    /// see it missing and both insert its row. A plain <c>SaveChanges</c> then fails on the primary
    /// key, and PostgreSQL aborts the whole transaction, so every <em>other</em> row of that call —
    /// and the session counters and GC-quarantine lifts saved with them — used to be thrown away
    /// with it, leaving stored bytes without rows until a later publish noticed. Here the rows go
    /// in with <c>INSERT … ON CONFLICT DO NOTHING</c>: a row someone else inserted first is exactly
    /// what this call wanted, and the rest are kept.
    /// </para>
    /// <para>
    /// Rows the context is already tracking as added (garbage-collection quarantine lifts restore
    /// rows that way) are taken over into the same conflict-tolerant insert, for the same reason.
    /// Providers without SQL (the in-memory test database) get the same semantics by filtering on
    /// the keys that exist.
    /// </para>
    /// </remarks>
    /// <returns>How many rows were actually inserted.</returns>
    public static Task<int> SaveWithChunkRowsAsync(BinStashDbContext db, IReadOnlyCollection<Chunk> rows, CancellationToken ct = default)
        => SaveWithRowsAsync(db, rows, static c => (c.ChunkStoreId, c.Checksum), InsertChunksSqlAsync, ct);

    /// <inheritdoc cref="SaveWithChunkRowsAsync"/>
    public static Task<int> SaveWithFileDefinitionRowsAsync(BinStashDbContext db, IReadOnlyCollection<FileDefinition> rows, CancellationToken ct = default)
        => SaveWithRowsAsync(db, rows, static f => (f.ChunkStoreId, f.Checksum), InsertFileDefinitionsSqlAsync, ct);

    private static async Task<int> SaveWithRowsAsync<T>(
        BinStashDbContext db,
        IReadOnlyCollection<T> rows,
        Func<T, (Guid Store, Hash32 Hash)> keyOf,
        Func<BinStashDbContext, IReadOnlyList<T>, CancellationToken, Task<int>> insertSql,
        CancellationToken ct)
        where T : class
    {
        // Everything to insert, the tracker's pending inserts of this type included, once per key.
        var tracked = db.ChangeTracker.Entries<T>().Where(static e => e.State == EntityState.Added).ToList();
        var all = new Dictionary<(Guid, Hash32), T>();
        foreach (var row in rows.Concat(tracked.Select(static e => e.Entity)))
            all.TryAdd(keyOf(row), row);

        foreach (var entry in tracked)
            entry.State = EntityState.Detached;

        if (!db.Database.IsRelational())
            return await SaveWithoutSqlAsync(db, all, ct);

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(ct)
                : null;

            await db.SaveChangesAsync(ct);

            var inserted = 0;
            foreach (var batch in all.Values.Chunk(BatchSize))
                inserted += await insertSql(db, batch, ct);

            if (transaction is not null)
                await transaction.CommitAsync(ct);

            return inserted;
        });

        static async Task<int> SaveWithoutSqlAsync(BinStashDbContext db, Dictionary<(Guid, Hash32), T> all, CancellationToken ct)
        {
            var set = db.Set<T>();
            var inserted = 0;
            foreach (var row in all.Values)
            {
                if (await set.FindAsync([.. KeyValues(row)], ct) is not null)
                    continue;

                set.Add(row);
                inserted++;
            }

            await db.SaveChangesAsync(ct);
            return inserted;
        }

        static object[] KeyValues(T row) => row switch
        {
            Chunk c => [c.ChunkStoreId, c.Checksum],
            FileDefinition f => [f.ChunkStoreId, f.Checksum],
            _ => throw new NotSupportedException(typeof(T).Name)
        };
    }

    private static Task<int> InsertChunksSqlAsync(BinStashDbContext db, IReadOnlyList<Chunk> rows, CancellationToken ct)
    {
        var (table, column) = Mapping<Chunk>(db);
        var sql =
            $"INSERT INTO {table} ({column(nameof(Chunk.ChunkStoreId))}, {column(nameof(Chunk.Checksum))}, {column(nameof(Chunk.Length))}, {column(nameof(Chunk.CompressedLength))}) " +
            "SELECT * FROM unnest(@stores, @hashes, @lengths, @compressed) ON CONFLICT DO NOTHING";

        return db.Database.ExecuteSqlRawAsync(sql,
        [
            new NpgsqlParameter("stores", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rows.Select(static r => r.ChunkStoreId).ToArray() },
            new NpgsqlParameter("hashes", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = rows.Select(static r => r.Checksum.GetBytes()).ToArray() },
            new NpgsqlParameter("lengths", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(static r => r.Length).ToArray() },
            new NpgsqlParameter("compressed", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(static r => r.CompressedLength).ToArray() },
        ], ct);
    }

    private static Task<int> InsertFileDefinitionsSqlAsync(BinStashDbContext db, IReadOnlyList<FileDefinition> rows, CancellationToken ct)
    {
        var (table, column) = Mapping<FileDefinition>(db);
        var sql =
            $"INSERT INTO {table} ({column(nameof(FileDefinition.ChunkStoreId))}, {column(nameof(FileDefinition.Checksum))}, {column(nameof(FileDefinition.Length))}) " +
            "SELECT * FROM unnest(@stores, @hashes, @lengths) ON CONFLICT DO NOTHING";

        return db.Database.ExecuteSqlRawAsync(sql,
        [
            new NpgsqlParameter("stores", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rows.Select(static r => r.ChunkStoreId).ToArray() },
            new NpgsqlParameter("hashes", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = rows.Select(static r => r.Checksum.GetBytes()).ToArray() },
            new NpgsqlParameter("lengths", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = rows.Select(static r => r.Length).ToArray() },
        ], ct);
    }

    /// <summary>The quoted table name and a quoted-column lookup for <typeparamref name="T"/>, from the EF model.</summary>
    private static (string Table, Func<string, string> Column) Mapping<T>(BinStashDbContext db)
    {
        var entity = db.Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException($"{typeof(T).Name} is not mapped.");
        var tableName = entity.GetTableName() ?? throw new InvalidOperationException($"{typeof(T).Name} has no table.");
        var schema = entity.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);

        var table = schema is null ? Quote(tableName) : $"{Quote(schema)}.{Quote(tableName)}";
        return (table, property => Quote(entity.FindProperty(property)?.GetColumnName(storeObject)
                                         ?? throw new InvalidOperationException($"{typeof(T).Name}.{property} is not mapped.")));

        static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// Removes the catalogue rows of chunks the store can no longer serve, so the next
    /// <c>chunks/missing</c> reports them and the client's upload stores them again — which now
    /// repairs a damaged entry instead of being deduplicated against it.
    /// </summary>
    /// <returns>How many rows were removed.</returns>
    public static async Task<int> ForgetChunksAsync(BinStashDbContext db, Guid chunkStoreId, IReadOnlyCollection<Hash32> hashes, CancellationToken ct = default)
    {
        var removed = 0;
        foreach (var batch in hashes.Distinct().Chunk(BatchSize))
        {
            if (db.Database.IsRelational())
            {
                removed += await db.Chunks.Where(c => c.ChunkStoreId == chunkStoreId && batch.Contains(c.Checksum)).ExecuteDeleteAsync(ct);
                continue;
            }

            var rows = await db.Chunks.Where(c => c.ChunkStoreId == chunkStoreId && batch.Contains(c.Checksum)).ToListAsync(ct);
            db.Chunks.RemoveRange(rows);
            removed += await SaveIgnoringConcurrentRemovalAsync(db, ct) ? rows.Count : 0;
        }

        return removed;
    }

    /// <summary>
    /// Removes the catalogue rows of file definitions the store can no longer serve (or that were
    /// proven not to describe their file), so the next <c>files/missing</c> reports them.
    /// </summary>
    /// <returns>How many rows were removed.</returns>
    public static async Task<int> ForgetFileDefinitionsAsync(BinStashDbContext db, Guid chunkStoreId, IReadOnlyCollection<Hash32> hashes, CancellationToken ct = default)
    {
        var removed = 0;
        foreach (var batch in hashes.Distinct().Chunk(BatchSize))
        {
            if (db.Database.IsRelational())
            {
                removed += await db.FileDefinitions.Where(f => f.ChunkStoreId == chunkStoreId && batch.Contains(f.Checksum)).ExecuteDeleteAsync(ct);
                continue;
            }

            var rows = await db.FileDefinitions.Where(f => f.ChunkStoreId == chunkStoreId && batch.Contains(f.Checksum)).ToListAsync(ct);
            db.FileDefinitions.RemoveRange(rows);
            removed += await SaveIgnoringConcurrentRemovalAsync(db, ct) ? rows.Count : 0;
        }

        return removed;
    }

    private static async Task<bool> SaveIgnoringConcurrentRemovalAsync(BinStashDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Another request removed the same rows first; gone is what both wanted.
            foreach (var entry in ex.Entries)
                entry.State = EntityState.Detached;
            await db.SaveChangesAsync(ct);
            return false;
        }
    }
}
