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
using BinStash.Core.Traffic;
using BinStash.Grpc;
using BinStash.Infrastructure.Data;
using BinStash.Server.Grpc;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Ingest;
using FluentAssertions;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static BinStash.Server.Tests.Ingest.IngestContentValidationTests;

namespace BinStash.Server.Tests.Ingest;

/// <summary>
/// Two sessions uploading the same content both see it missing and both insert its catalogue row.
/// The loser's whole call used to be thrown away on the unique violation — its other rows, its
/// session counters and its GC-quarantine lifts — leaving stored bytes without rows and failing the
/// session's finalize. Now only the conflicting row is skipped.
/// </summary>
/// <remarks>
/// The in-memory tests pin the semantics; the PostgreSQL tests are what proves them, because the
/// failure mode (a unique violation aborting the transaction) only exists there. They run when
/// <c>BINSTASH_TEST_POSTGRES</c> holds a connection string to a server the test may create and drop
/// a scratch database on, and are skipped otherwise.
/// </remarks>
public sealed class CatalogueRowConflictTests : IAsyncDisposable
{
    private const string PostgresVariable = "BINSTASH_TEST_POSTGRES";

    private readonly Guid _repoId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly InMemoryChunkStoreService _store = new();
    private DbContextOptions<BinStashDbContext> _options = null!;
    private string? _scratchDatabase;
    private Guid _chunkStoreId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hash32 HashOf(byte[] data) => new(Blake3.Hasher.Hash(data).AsSpan());

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        if (_scratchDatabase is null)
            return;

        await using var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable(PostgresVariable));
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_scratchDatabase}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private async Task UseInMemoryAsync()
    {
        _options = new DbContextOptionsBuilder<BinStashDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await SeedAsync();
    }

    private async Task UsePostgresAsync()
    {
        var admin = Environment.GetEnvironmentVariable(PostgresVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(admin), $"set {PostgresVariable} to a PostgreSQL connection string to run this test");

        _scratchDatabase = $"binstash_test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{_scratchDatabase}\"", connection);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var builder = new NpgsqlConnectionStringBuilder(admin) { Database = _scratchDatabase };
        _options = new DbContextOptionsBuilder<BinStashDbContext>().UseNpgsql(builder.ConnectionString).Options;

        await using (var db = new BinStashDbContext(_options))
            await db.Database.MigrateAsync(Ct);

        await SeedAsync();
    }

    private async Task SeedAsync()
    {
        await using var db = new BinStashDbContext(_options);
        var tenant = new Tenant { Slug = "t-" + Guid.NewGuid().ToString("N")[..8], Name = "t", CreatedAt = DateTimeOffset.UtcNow };
        var chunkStore = new ChunkStore("test-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/test" });
        var repo = new Repository { Name = "test-repo", ChunkStore = chunkStore, TenantId = tenant.Id };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, _repoId);

        db.Tenants.Add(tenant);
        db.ChunkStores.Add(chunkStore);
        db.Repositories.Add(repo);
        db.IngestSessions.Add(new IngestSession
        {
            Id = _sessionId,
            RepoId = _repoId,
            Repository = repo,
            State = IngestSessionState.InProgress,
            StartedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        await db.SaveChangesAsync(Ct);
        _chunkStoreId = chunkStore.Id;
    }

    /// <summary>While this call stores <paramref name="contested"/>, another session catalogues it first.</summary>
    private void InsertRowConcurrently(Hash32 contested, int length)
    {
        _store.OnStoreChunk = async hash =>
        {
            if (hash != contested)
                return;

            await using var other = new BinStashDbContext(_options);
            other.Chunks.Add(new Chunk { Checksum = hash, ChunkStoreId = _chunkStoreId, Length = length, CompressedLength = length });
            await other.SaveChangesAsync(Ct);
        };
    }

    private async Task UploadChunksViaGrpcAsync(BinStashDbContext db, IReadOnlyList<byte[]> chunks)
    {
        var service = new IngestGrpcService(db, _store, new AllowAllAuthorizationService(), new NoOpMetering(), new BufferedTrafficRecorder(),
            new GcQuarantineService(db, NullLogger<GcQuarantineService>.Instance), NullLogger<IngestGrpcService>.Instance);

        await service.UploadChunks(
            new ListStreamReader<UploadChunkRequest>(chunks.Select(c => new UploadChunkRequest
            {
                Checksum = ByteString.CopyFrom(HashOf(c).GetBytes()),
                Data = ByteString.CopyFrom(c)
            }).ToList()),
            new FakeServerCallContext(_sessionId, _repoId));
    }

    private async Task Grpc_call_keeps_its_other_rows_when_another_session_catalogued_one_chunk_first()
    {
        var chunks = Enumerable.Range(0, 5).Select(_ => RandomBytes(200)).ToList();
        InsertRowConcurrently(HashOf(chunks[2]), 200);

        await using (var db = new BinStashDbContext(_options))
            await UploadChunksViaGrpcAsync(db, chunks);

        await using var check = new BinStashDbContext(_options);
        (await check.Chunks.Select(c => c.Checksum).ToListAsync(Ct)).Should().BeEquivalentTo(chunks.Select(HashOf),
            "the other four rows must survive the conflict on the fifth");
        var session = await check.IngestSessions.SingleAsync(Ct);
        session.ChunksSeenTotal.Should().Be(5, "the session's counters are saved too");
        session.ChunksSeenNew.Should().Be(5);
    }

    private async Task Rows_restored_from_a_gc_quarantine_and_rows_inserted_by_another_session_do_not_collide()
    {
        var chunks = Enumerable.Range(0, 3).Select(_ => RandomBytes(150)).ToList();
        var quarantined = HashOf(chunks[0]);

        await using (var db = new BinStashDbContext(_options))
        {
            db.ChunkStoreGcTombstones.Add(new ChunkStoreGcTombstone
            {
                ChunkStoreId = _chunkStoreId, Category = GcObjectCategory.Chunk, Checksum = quarantined, BucketPrefix = quarantined.ToHexString()[..3], RunId = Guid.NewGuid(),
                LogicalLength = 150, CompressedLength = 150, QuarantinedAt = DateTimeOffset.UtcNow, EligibleAt = DateTimeOffset.UtcNow.AddHours(24)
            });
            await db.SaveChangesAsync(Ct);
        }

        InsertRowConcurrently(HashOf(chunks[1]), 150);
        await using (var db = new BinStashDbContext(_options))
            await UploadChunksViaGrpcAsync(db, chunks);

        await using var check = new BinStashDbContext(_options);
        (await check.Chunks.CountAsync(Ct)).Should().Be(3);
        (await check.ChunkStoreGcTombstones.CountAsync(Ct)).Should().Be(0, "the quarantine lift is kept");
    }

    private async Task File_definition_rows_keep_the_rest_when_one_was_catalogued_first()
    {
        await using var db = new BinStashDbContext(_options);
        var rows = Enumerable.Range(0, 4).Select(_ => new FileDefinition { Checksum = HashOf(RandomBytes(20)), ChunkStoreId = _chunkStoreId, Length = 20 }).ToList();

        await using (var other = new BinStashDbContext(_options))
        {
            other.FileDefinitions.Add(new FileDefinition { Checksum = rows[1].Checksum, ChunkStoreId = _chunkStoreId, Length = 20 });
            await other.SaveChangesAsync(Ct);
        }

        (await CatalogueRows.SaveWithFileDefinitionRowsAsync(db, rows, Ct)).Should().Be(3);

        await using var check = new BinStashDbContext(_options);
        (await check.FileDefinitions.Select(f => f.Checksum).ToListAsync(Ct)).Should().BeEquivalentTo(rows.Select(r => r.Checksum));
    }

    [Fact]
    public async Task InMemory_grpc_call_keeps_its_other_rows_on_a_conflict()
    {
        await UseInMemoryAsync();
        await Grpc_call_keeps_its_other_rows_when_another_session_catalogued_one_chunk_first();
    }

    [Fact]
    public async Task InMemory_quarantine_lift_and_conflict_do_not_collide()
    {
        await UseInMemoryAsync();
        await Rows_restored_from_a_gc_quarantine_and_rows_inserted_by_another_session_do_not_collide();
    }

    [Fact]
    public async Task InMemory_file_definition_rows_keep_the_rest_on_a_conflict()
    {
        await UseInMemoryAsync();
        await File_definition_rows_keep_the_rest_when_one_was_catalogued_first();
    }

    [Fact]
    public async Task Postgres_grpc_call_keeps_its_other_rows_on_a_unique_violation()
    {
        await UsePostgresAsync();
        await Grpc_call_keeps_its_other_rows_when_another_session_catalogued_one_chunk_first();
    }

    [Fact]
    public async Task Postgres_quarantine_lift_and_conflict_do_not_collide()
    {
        await UsePostgresAsync();
        await Rows_restored_from_a_gc_quarantine_and_rows_inserted_by_another_session_do_not_collide();
    }

    [Fact]
    public async Task Postgres_file_definition_rows_keep_the_rest_on_a_unique_violation()
    {
        await UsePostgresAsync();
        await File_definition_rows_keep_the_rest_when_one_was_catalogued_first();
    }
}
