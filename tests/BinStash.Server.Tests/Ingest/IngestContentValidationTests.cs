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
using System.Reflection;
using System.Security.Claims;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Ingest;
using BinStash.Core.Billing;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Ingestion;
using BinStash.Core.Serialization.Utils;
using BinStash.Core.Storage.Stats;
using BinStash.Core.Traffic;
using BinStash.Grpc;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Endpoints;
using BinStash.Server.Grpc;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Ingest;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ZstdNet;

namespace BinStash.Server.Tests.Ingest;

/// <summary>
/// Every ingest path verifies what a client sends before it is stored or catalogued (F12 in
/// docs/data-integrity-assessment.md): chunk bytes must hash to their claimed checksum, and a file
/// definition must reassemble to exactly the file it names.
/// </summary>
public sealed class IngestContentValidationTests : IDisposable
{
    private readonly BinStashDbContext _db;
    private readonly InMemoryChunkStoreService _store = new();
    private readonly Guid _repoId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private ChunkStore _chunkStore = null!;

    public IngestContentValidationTests()
    {
        var options = new DbContextOptionsBuilder<BinStashDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new BinStashDbContext(options);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hash32 HashOf(byte[] data) => new(Blake3.Hasher.Hash(data).AsSpan());

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private async Task SeedAsync()
    {
        _chunkStore = new ChunkStore("test-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/test" });
        var repo = new Repository { Name = "test-repo", ChunkStore = _chunkStore, TenantId = Guid.NewGuid() };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, _repoId);

        _db.ChunkStores.Add(_chunkStore);
        _db.Repositories.Add(repo);
        _db.IngestSessions.Add(new IngestSession
        {
            Id = _sessionId,
            RepoId = _repoId,
            Repository = repo,
            State = IngestSessionState.InProgress,
            StartedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        await _db.SaveChangesAsync(Ct);
    }

    private IngestGrpcService NewGrpcService() => new(
        _db, _store, new AllowAllAuthorizationService(), new NoOpMetering(), new BufferedTrafficRecorder(),
        new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLogger<IngestGrpcService>.Instance);

    private static Task<IResult> InvokeEndpoint(string name, params object?[] args)
    {
        var method = typeof(IngestSessionEndpoints).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return (Task<IResult>)method!.Invoke(null, args)!;
    }

    private static int StatusOf(IResult result)
        => result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode ?? 200;

    private HttpRequest SessionRequest(Stream? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ingest-Session-Id"] = _sessionId.ToString();
        if (body is not null)
            context.Request.Body = body;
        return context.Request;
    }

    // ---------------------------------------------------------------------------------------
    // Chunks

    [Fact]
    public async Task Rest_single_chunk_with_wrong_hash_is_rejected_and_nothing_is_recorded()
    {
        await SeedAsync();
        var data = RandomBytes(100);
        var claimed = HashOf(RandomBytes(100));

        var result = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, claimed.ToHexString(), _db,
            new MemoryStream(data), _store, new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));

        StatusOf(result).Should().Be(400);
        _store.ChunkWrites.Should().BeEmpty();
        (await _db.Chunks.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Rest_single_chunk_with_wrong_hash_is_rejected_even_when_the_claimed_hash_is_already_stored()
    {
        await SeedAsync();
        var known = RandomBytes(100);
        var knownHash = HashOf(known);
        _db.Chunks.Add(new Chunk { Checksum = knownHash, ChunkStoreId = _chunkStore.Id, Length = known.Length, CompressedLength = known.Length });
        await _db.SaveChangesAsync(Ct);

        var result = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, knownHash.ToHexString(), _db,
            new MemoryStream(RandomBytes(100)), _store, new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));

        StatusOf(result).Should().Be(400, "a client that sends the wrong bytes must be told so, not told its upload succeeded");
    }

    [Fact]
    public async Task Rest_single_chunk_with_non_hex_checksum_is_a_bad_request()
    {
        await SeedAsync();

        var result = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, new string('z', 64), _db,
            new MemoryStream(RandomBytes(10)), _store, new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));

        StatusOf(result).Should().Be(400);
    }

    [Fact]
    public async Task Rest_single_chunk_with_correct_hash_is_stored_and_recorded()
    {
        await SeedAsync();
        var data = RandomBytes(100);

        var result = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, HashOf(data).ToHexString(), _db,
            new MemoryStream(data), _store, new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));

        StatusOf(result).Should().Be(200);
        _store.Chunks.Should().ContainKey(HashOf(data));
        (await _db.Chunks.SingleAsync(Ct)).Checksum.Should().Be(HashOf(data));
    }

    [Fact]
    public async Task Rest_chunk_batch_with_one_wrong_hash_is_rejected_and_nothing_of_it_is_stored()
    {
        await SeedAsync();
        var good = RandomBytes(100);
        var bad = RandomBytes(100);

        var chunks = new List<BinStash.Contracts.ChunkStore.ChunkUploadDto>
        {
            new() { Checksum = HashOf(good).ToHexString(), Data = good },
            new() { Checksum = HashOf(RandomBytes(100)).ToHexString(), Data = bad },
        };

        var result = await InvokeEndpoint("UploadChunksBatchAsync", _repoId, chunks, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), new BufferedTrafficRecorder(), SessionRequest());

        StatusOf(result).Should().Be(400);
        _store.ChunkWrites.Should().BeEmpty("the whole batch is verified before any of it is stored");
        (await _db.Chunks.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Grpc_chunk_with_wrong_hash_is_invalid_argument_and_nothing_is_recorded()
    {
        await SeedAsync();
        var good = RandomBytes(100);
        var requests = new[]
        {
            new UploadChunkRequest { Checksum = ByteString.CopyFrom(HashOf(good).GetBytes()), Data = ByteString.CopyFrom(good) },
            new UploadChunkRequest { Checksum = ByteString.CopyFrom(HashOf(RandomBytes(100)).GetBytes()), Data = ByteString.CopyFrom(RandomBytes(100)) },
        };

        var act = () => NewGrpcService().UploadChunks(new ListStreamReader<UploadChunkRequest>(requests), new FakeServerCallContext(_sessionId, _repoId));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        _store.ChunkWrites.Should().BeEmpty("the mismatch is found before the batch is flushed to the store");
        (await _db.Chunks.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Grpc_chunk_with_wrong_hash_is_rejected_even_when_the_claimed_hash_is_already_stored()
    {
        await SeedAsync();
        var known = RandomBytes(100);
        _db.Chunks.Add(new Chunk { Checksum = HashOf(known), ChunkStoreId = _chunkStore.Id, Length = 100, CompressedLength = 100 });
        await _db.SaveChangesAsync(Ct);

        var requests = new[]
        {
            new UploadChunkRequest { Checksum = ByteString.CopyFrom(HashOf(known).GetBytes()), Data = ByteString.CopyFrom(RandomBytes(100)) },
        };

        var act = () => NewGrpcService().UploadChunks(new ListStreamReader<UploadChunkRequest>(requests), new FakeServerCallContext(_sessionId, _repoId));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    // ---------------------------------------------------------------------------------------
    // File definitions

    /// <summary>A file split into three stored chunks.</summary>
    private (Hash32 FileHash, long Length, List<Hash32> Chunks) StoredFile()
    {
        var parts = new[] { RandomBytes(1000), RandomBytes(700), RandomBytes(1300) };
        foreach (var part in parts)
            _store.Chunks[HashOf(part)] = part;

        var whole = parts.SelectMany(p => p).ToArray();
        return (HashOf(whole), whole.Length, parts.Select(HashOf).ToList());
    }

    private static async Task<byte[]> EncodeFileDefinitionsAsync(params (Hash32 FileHash, long Length, List<Hash32> Chunks)[] defs)
    {
        // Same wire format as BinStash.Cli's BuildFileDefinitionsBatchPayloadAsync.
        var hashes = defs.SelectMany(d => d.Chunks).Distinct().ToList();
        var index = hashes.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);

        using var ms = new MemoryStream();
        await using (var compression = new CompressionStream(ms))
        {
            await compression.WriteAsync(ChecksumCompressor.TransposeCompress(hashes.Select(h => h.GetBytes()).ToList()));
            await VarIntUtils.WriteVarIntAsync(compression, defs.Length);
            foreach (var (fileHash, length, chunks) in defs)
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

    private async Task UploadFileDefinitionsViaGrpcAsync(params (Hash32 FileHash, long Length, List<Hash32> Chunks)[] defs)
    {
        var payload = await EncodeFileDefinitionsAsync(defs);
        await NewGrpcService().UploadFileDefinitions(
            new ListStreamReader<UploadFileDefinitionsRequest>([new UploadFileDefinitionsRequest { Payload = ByteString.CopyFrom(payload) }]),
            new FakeServerCallContext(_sessionId, _repoId));
    }

    [Fact]
    public async Task Grpc_valid_file_definition_is_stored_and_recorded()
    {
        await SeedAsync();
        var file = StoredFile();

        await UploadFileDefinitionsViaGrpcAsync(file);

        _store.FileDefinitions.Should().ContainKey(file.FileHash);
        (await _db.FileDefinitions.SingleAsync(Ct)).Checksum.Should().Be(file.FileHash);
    }

    public static TheoryData<string> InvalidDefinitions => new()
    {
        "missing-chunk",
        "wrong-order",
        "length-too-short",
        "length-too-long",
        "dropped-chunk",
        "empty-with-chunks",
        "nonempty-without-chunks",
    };

    private (Hash32 FileHash, long Length, List<Hash32> Chunks) Corrupt(string kind, (Hash32 FileHash, long Length, List<Hash32> Chunks) file) => kind switch
    {
        "missing-chunk" => (file.FileHash, file.Length, [file.Chunks[0], HashOf(RandomBytes(700)), file.Chunks[2]]),
        "wrong-order" => (file.FileHash, file.Length, [file.Chunks[1], file.Chunks[0], file.Chunks[2]]),
        "length-too-short" => (file.FileHash, file.Length - 1, file.Chunks),
        "length-too-long" => (file.FileHash, file.Length + 1, file.Chunks),
        "dropped-chunk" => (file.FileHash, file.Length - 1300, [file.Chunks[0], file.Chunks[1]]),
        "empty-with-chunks" => (file.FileHash, 0, file.Chunks),
        "nonempty-without-chunks" => (file.FileHash, file.Length, []),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [MemberData(nameof(InvalidDefinitions))]
    public async Task Grpc_invalid_file_definition_is_invalid_argument_and_nothing_is_stored(string kind)
    {
        await SeedAsync();
        var valid = StoredFile();
        var bad = Corrupt(kind, valid);

        // Sent on its own: "nonempty-without-chunks" is then a batch that names no chunks at all,
        // encoded the way older clients encode it, which used to decode as an empty batch.
        var act = () => UploadFileDefinitionsViaGrpcAsync(bad);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        _store.FileDefinitions.Should().BeEmpty();
        (await _db.FileDefinitions.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Grpc_batch_with_one_invalid_definition_stores_none_of_it()
    {
        await SeedAsync();
        var good = StoredFile();
        var bad = Corrupt("wrong-order", StoredFile());

        var act = () => UploadFileDefinitionsViaGrpcAsync(good, bad);

        await act.Should().ThrowAsync<RpcException>();
        _store.FileDefinitions.Should().BeEmpty("the batch is validated in full before any definition is stored");
    }

    [Fact]
    public async Task Grpc_malformed_file_definition_payload_is_invalid_argument()
    {
        await SeedAsync();

        var act = () => NewGrpcService().UploadFileDefinitions(
            new ListStreamReader<UploadFileDefinitionsRequest>([new UploadFileDefinitionsRequest { Payload = ByteString.CopyFrom(RandomBytes(64)) }]),
            new FakeServerCallContext(_sessionId, _repoId));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [Fact]
    public async Task Grpc_stored_definition_that_is_invalid_is_not_adopted_by_a_correct_upload()
    {
        await SeedAsync();
        var file = StoredFile();

        // A definition written before validation existed: the store holds it, the catalogue does not.
        _store.FileDefinitions[file.FileHash] = new FileDefinitionRecord
        {
            FileHash = file.FileHash, FileLength = file.Length, ChunkHashes = [file.Chunks[2], file.Chunks[1], file.Chunks[0]]
        }.Serialize();

        var act = () => UploadFileDefinitionsViaGrpcAsync(file);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Internal);
        (await _db.FileDefinitions.CountAsync(Ct)).Should().Be(0);
    }

    /// <summary>
    /// BinStash.StoreMigration writes FileLength 0 for legacy definitions whose catalogue row was
    /// missing. Such a stored definition is still correct content-wise and must be adopted.
    /// </summary>
    [Fact]
    public async Task Grpc_stored_legacy_definition_without_a_length_is_adopted_when_its_content_verifies()
    {
        await SeedAsync();
        var file = StoredFile();
        _store.FileDefinitions[file.FileHash] = new FileDefinitionRecord
        {
            FileHash = file.FileHash, FileLength = 0, ChunkHashes = file.Chunks
        }.Serialize();

        await UploadFileDefinitionsViaGrpcAsync(file);

        (await _db.FileDefinitions.SingleAsync(Ct)).Checksum.Should().Be(file.FileHash);
    }

    [Fact]
    public async Task Rest_invalid_file_definition_is_a_bad_request_and_nothing_is_stored()
    {
        await SeedAsync();
        var bad = Corrupt("wrong-order", StoredFile());

        var result = await InvokeEndpoint("UploadFileDefinitionsBatchAsync", _repoId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance,
            SessionRequest(new MemoryStream(await EncodeFileDefinitionsAsync(bad))));

        StatusOf(result).Should().Be(400);
        _store.FileDefinitions.Should().BeEmpty();
        (await _db.FileDefinitions.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Rest_valid_file_definition_is_stored()
    {
        await SeedAsync();
        var file = StoredFile();

        var result = await InvokeEndpoint("UploadFileDefinitionsBatchAsync", _repoId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance,
            SessionRequest(new MemoryStream(await EncodeFileDefinitionsAsync(file))));

        StatusOf(result).Should().Be(201);
        _store.FileDefinitions.Should().ContainKey(file.FileHash);
    }

    [Fact]
    public async Task Rest_malformed_file_definition_payload_is_a_bad_request()
    {
        await SeedAsync();

        var result = await InvokeEndpoint("UploadFileDefinitionsBatchAsync", _repoId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance,
            SessionRequest(new MemoryStream(RandomBytes(64))));

        StatusOf(result).Should().Be(400);
    }

    // ---------------------------------------------------------------------------------------
    // Empty files (a batch that names no chunks at all)

    private static readonly Hash32 EmptyFileHash = HashOf([]);

    [Fact]
    public async Task Grpc_batch_of_only_empty_files_is_stored_and_recorded()
    {
        await SeedAsync();

        // The current encoder's form of an empty chunk list.
        var payload = await FileDefinitionBatchCodec.EncodeAsync([new(EmptyFileHash, ([], 0L))], Ct);
        await NewGrpcService().UploadFileDefinitions(
            new ListStreamReader<UploadFileDefinitionsRequest>([new UploadFileDefinitionsRequest { Payload = ByteString.CopyFrom(payload) }]),
            new FakeServerCallContext(_sessionId, _repoId));

        _store.FileDefinitions.Should().ContainKey(EmptyFileHash);
        var row = await _db.FileDefinitions.SingleAsync(Ct);
        row.Checksum.Should().Be(EmptyFileHash);
        row.Length.Should().Be(0);
    }

    [Fact]
    public async Task Grpc_batch_of_only_empty_files_from_an_older_client_is_stored_and_recorded()
    {
        await SeedAsync();

        // EncodeFileDefinitionsAsync is the pre-fix encoder: an empty list is two zero bytes.
        await UploadFileDefinitionsViaGrpcAsync((EmptyFileHash, 0, []));

        (await _db.FileDefinitions.SingleAsync(Ct)).Checksum.Should().Be(EmptyFileHash);
    }

    [Fact]
    public async Task Rest_batch_of_only_empty_files_is_stored_and_recorded()
    {
        await SeedAsync();

        var result = await InvokeEndpoint("UploadFileDefinitionsBatchAsync", _repoId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance,
            SessionRequest(new MemoryStream(await EncodeFileDefinitionsAsync((EmptyFileHash, 0, [])))));

        StatusOf(result).Should().Be(201);
        (await _db.FileDefinitions.SingleAsync(Ct)).Checksum.Should().Be(EmptyFileHash);
    }

    // ---------------------------------------------------------------------------------------
    // Chunks the store lost after they were catalogued (F13)

    private async Task CatalogueAsync(params Hash32[] chunks)
    {
        foreach (var chunk in chunks)
            _db.Chunks.Add(new Chunk { Checksum = chunk, ChunkStoreId = _chunkStore.Id, Length = 1, CompressedLength = 1 });
        await _db.SaveChangesAsync(Ct);
    }

    /// <summary>A stored, catalogued file whose second chunk the store then loses (index entry and bytes).</summary>
    private async Task<((Hash32 FileHash, long Length, List<Hash32> Chunks) File, byte[] LostBytes)> FileWithLostChunkAsync()
    {
        var file = StoredFile();
        await CatalogueAsync(file.Chunks.ToArray());
        _store.Chunks.TryRemove(file.Chunks[1], out var lost);
        return (file, lost!);
    }

    [Fact]
    public async Task Grpc_lost_chunk_is_data_loss_its_row_is_dropped_and_a_reupload_completes_the_definition()
    {
        await SeedAsync();
        var (file, lostBytes) = await FileWithLostChunkAsync();

        var act = () => UploadFileDefinitionsViaGrpcAsync(file);

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StatusCode.Should().Be(StatusCode.DataLoss, "the store lost the data; the client did nothing wrong");
        ex.Trailers.GetValue(LostChunks.TrailerKey).Should().Be(file.Chunks[1].ToHexString());
        _store.FileDefinitions.Should().BeEmpty();

        // The stale row is gone, so the missing-chunks query reports the chunk again...
        (await _db.Chunks.Select(c => c.Checksum).ToListAsync(Ct)).Should().BeEquivalentTo([file.Chunks[0], file.Chunks[2]]);

        // ...the client uploads it, the store takes it as new, and the definition goes through.
        await NewGrpcService().UploadChunks(
            new ListStreamReader<UploadChunkRequest>([new UploadChunkRequest { Checksum = ByteString.CopyFrom(file.Chunks[1].GetBytes()), Data = ByteString.CopyFrom(lostBytes) }]),
            new FakeServerCallContext(_sessionId, _repoId));
        await UploadFileDefinitionsViaGrpcAsync(file);

        _store.FileDefinitions.Should().ContainKey(file.FileHash);
        (await _db.FileDefinitions.SingleAsync(Ct)).Checksum.Should().Be(file.FileHash);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
    }

    [Fact]
    public async Task Grpc_chunk_still_indexed_but_unreadable_is_internal_and_its_row_is_kept()
    {
        await SeedAsync();
        var file = StoredFile();
        await CatalogueAsync(file.Chunks.ToArray());
        _store.PackMissing[file.Chunks[1]] = true;

        var act = () => UploadFileDefinitionsViaGrpcAsync(file);

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StatusCode.Should().Be(StatusCode.Internal, "a re-upload would be deduplicated against the dead index entry");
        ex.Trailers.Get(LostChunks.TrailerKey).Should().BeNull();
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3, "the row is not dropped when an upload cannot repair the chunk");
    }

    [Fact]
    public async Task Grpc_chunk_unknown_to_catalogue_and_store_is_still_a_client_error()
    {
        await SeedAsync();
        var file = StoredFile();
        await CatalogueAsync(file.Chunks[0], file.Chunks[2]);
        _store.Chunks.TryRemove(file.Chunks[1], out _);

        var act = () => UploadFileDefinitionsViaGrpcAsync(file);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(2);
    }

    [Fact]
    public async Task Rest_lost_chunk_is_a_500_problem_listing_it_and_its_row_is_dropped()
    {
        await SeedAsync();
        var (file, _) = await FileWithLostChunkAsync();

        var result = await InvokeEndpoint("UploadFileDefinitionsBatchAsync", _repoId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance,
            SessionRequest(new MemoryStream(await EncodeFileDefinitionsAsync(file))));

        StatusOf(result).Should().Be(500);
        var problem = result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>().Which.ProblemDetails;
        problem.Extensions[LostChunks.TrailerKey].Should().Be(file.Chunks[1].ToHexString());
        (await _db.Chunks.AnyAsync(c => c.Checksum == file.Chunks[1], Ct)).Should().BeFalse();
        _store.FileDefinitions.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------------------
    // gRPC chunk calls larger than one flush batch (64)

    [Fact]
    public async Task Grpc_bad_chunk_after_the_first_flush_leaves_bytes_without_rows_and_a_retry_heals_them()
    {
        await SeedAsync();
        var chunks = Enumerable.Range(0, 150).Select(_ => RandomBytes(64)).ToList();
        UploadChunkRequest Request(byte[] data, Hash32? claimed = null) => new()
        {
            Checksum = ByteString.CopyFrom((claimed ?? HashOf(data)).GetBytes()),
            Data = ByteString.CopyFrom(data)
        };

        var withBadOne = chunks.Select(c => Request(c)).ToList();
        withBadOne[100] = Request(chunks[100], HashOf(RandomBytes(64)));

        var act = () => NewGrpcService().UploadChunks(new ListStreamReader<UploadChunkRequest>(withBadOne), new FakeServerCallContext(_sessionId, _repoId));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);

        // The first 64 were flushed to the store before message 100 arrived; none got a row.
        _store.ChunkWrites.Should().HaveCount(64);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(0, "a catalogue row is only ever saved once the whole call succeeded");

        // The corrected retry (what a client does after chunks/missing reports all 150) writes a
        // row for every chunk, including the 64 whose bytes were already stored.
        await NewGrpcService().UploadChunks(new ListStreamReader<UploadChunkRequest>(chunks.Select(c => Request(c)).ToList()), new FakeServerCallContext(_sessionId, _repoId));

        (await _db.Chunks.CountAsync(Ct)).Should().Be(150);
        foreach (var chunk in chunks)
            (await _store.RetrieveChunkAsync(_chunkStore, HashOf(chunk).ToHexString())).Should().Equal(chunk);
    }

    // ---------------------------------------------------------------------------------------
    // Hash inputs

    [Theory]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    [InlineData("abc")]
    [InlineData(null)]
    public async Task Rest_chunk_batch_with_an_invalid_checksum_is_a_bad_request(string? checksum)
    {
        await SeedAsync();
        var chunks = new List<BinStash.Contracts.ChunkStore.ChunkUploadDto> { new() { Checksum = checksum!, Data = RandomBytes(10) } };

        var result = await InvokeEndpoint("UploadChunksBatchAsync", _repoId, chunks, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), new BufferedTrafficRecorder(), SessionRequest());

        StatusOf(result).Should().Be(400);
        _store.ChunkWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task Rest_single_chunk_with_a_partly_hex_checksum_is_a_bad_request()
    {
        await SeedAsync();

        var result = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, new string('a', 63) + "g", _db,
            new MemoryStream(RandomBytes(10)), _store, new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));

        StatusOf(result).Should().Be(400);
    }

    // ---------------------------------------------------------------------------------------
    // Finalize

    /// <summary>
    /// Older CLIs expanded ZIP files into their members. The download endpoint cannot serve such
    /// artifacts, so a release containing one must be refused at finalize, with nothing committed.
    /// </summary>
    [Fact]
    public async Task Finalize_refuses_a_release_with_artifacts_the_download_cannot_serve()
    {
        await SeedAsync();
        _db.IngestSessions.Single().IntendedRelease = "1.0.0";
        await _db.SaveChangesAsync(Ct);

        var package = new BinStash.Contracts.Release.ReleasePackage
        {
            Version = "1.0.0",
            OutputArtifacts =
            [
                new BinStash.Contracts.Release.OutputArtifact
                {
                    Path = "comp/plain.bin", ComponentName = "comp", Kind = BinStash.Contracts.Release.OutputArtifactKind.File,
                    RequiresBytePerfectReconstruction = false,
                    Backing = new BinStash.Contracts.Release.OpaqueBlobBacking { ContentHash = HashOf([1]), Length = 1 },
                },
                new BinStash.Contracts.Release.OutputArtifact
                {
                    Path = "comp/archive.zip", ComponentName = "comp", Kind = BinStash.Contracts.Release.OutputArtifactKind.File,
                    RequiresBytePerfectReconstruction = true,
                    Backing = new BinStash.Contracts.Release.ReconstructedContainerBacking
                    {
                        FormatId = "zip", ReconstructionKind = default,
                    },
                },
            ],
        };

        var rdef = (await BinStash.Core.Serialization.ReleasePackageSerializer.SerializeAsync(package, cancellationToken: Ct)).Data;
        var context = new DefaultHttpContext();
        context.Request.ContentType = "multipart/form-data; boundary=test";
        context.Request.Form = new FormCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
            new FormFileCollection
            {
                new FormFile(new MemoryStream(rdef), 0, rdef.Length, "releaseDefinition", "release.rdef")
                {
                    Headers = new HeaderDictionary(), ContentType = "application/x-bs-rdef"
                }
            });

        var result = await InvokeEndpoint("FinalizeIngestSessionAsync", _repoId, _sessionId, _db, _store,
            new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance), null, null, null, context.Request);

        StatusOf(result).Should().Be(400);
        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.BadRequest<string>>().Which.Value.Should().Contain("comp/archive.zip");
        _store.ReleasePackageWrites.Should().Be(0, "nothing of a refused release may be committed");
        (await _db.Releases.CountAsync(Ct)).Should().Be(0);
        (await _db.IngestSessions.AsNoTracking().SingleAsync(Ct)).State.Should().Be(IngestSessionState.InProgress);
    }

    // ---------------------------------------------------------------------------------------
    // Fakes

    /// <summary>Chunk and file-definition store in memory; unknown chunks are a KeyNotFound, as in ObjectStore.</summary>
    private sealed class InMemoryChunkStoreService : IChunkStoreService
    {
        public ConcurrentDictionary<Hash32, byte[]> Chunks { get; } = new();
        public ConcurrentDictionary<Hash32, byte[]> FileDefinitions { get; } = new();
        public ConcurrentQueue<Hash32> ChunkWrites { get; } = new();

        public Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(ChunkStore store, string chunkId, ReadOnlyMemory<byte> chunkData)
        {
            var hash = HashOf(chunkData.ToArray());
            ChunkWrites.Enqueue(hash);
            var wasNew = Chunks.TryAdd(hash, chunkData.ToArray());
            return Task.FromResult((true, wasNew, chunkData.Length));
        }

        /// <summary>Chunks still indexed whose pack is gone: reads fail with FileNotFound, as in ObjectStore.</summary>
        public ConcurrentDictionary<Hash32, bool> PackMissing { get; } = new();

        public Task<byte[]?> RetrieveChunkAsync(ChunkStore store, string chunkId)
        {
            var hash = Hash32.FromHexString(chunkId);
            if (PackMissing.ContainsKey(hash))
                throw new FileNotFoundException("pack file missing", chunkId);

            return Chunks.TryGetValue(hash, out var data)
                ? Task.FromResult<byte[]?>(data)
                : throw new System.Collections.Generic.KeyNotFoundException(chunkId);
        }

        public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ChunkStore store, ReadOnlyMemory<byte> data)
        {
            var hash = FileDefinitionRecord.Deserialize(data.Span).FileHash;
            var wasNew = FileDefinitions.TryAdd(hash, data.ToArray());
            return Task.FromResult((true, hash, wasNew, data.Length));
        }

        public Task<byte[]?> RetrieveFileDefinitionAsync(ChunkStore store, string fileHash)
            => Task.FromResult(FileDefinitions.TryGetValue(Hash32.FromHexString(fileHash), out var blob) ? blob : null);

        public int ReleasePackageWrites;

        public Task<bool> StoreReleasePackageAsync(ChunkStore store, ReadOnlyMemory<byte> packageData)
        {
            Interlocked.Increment(ref ReleasePackageWrites);
            return Task.FromResult(true);
        }
        public Task<byte[]?> RetrieveReleasePackageAsync(ChunkStore store, string packageId) => Task.FromResult<byte[]?>(null);
        public Task<bool> DeleteReleasePackageAsync(ChunkStore store, string packageId) => Task.FromResult(true);
        public Task<bool> RebuildStorageAsync(ChunkStore store) => Task.FromResult(true);
        public Task<bool> RebuildStorageWithProgressAsync(ChunkStore store, IProgress<bool> progress, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(ChunkStore store, IReadOnlyCollection<string> fileHashes) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(ChunkStore store, IReadOnlyCollection<string> packageIds) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync(ChunkStore store) => Task.FromResult(new ChunkStorePhysicalStats());
    }

    private sealed class NoOpMetering : IUsageMeteringService
    {
        public void RecordIngest(Guid tenantId, long bytes) { }
        public void RecordEgress(Guid tenantId, long bytes) { }
        public Task RecordStorageSnapshotAsync(Guid tenantId, long bytes, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AllowAllAuthorizationService : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(AuthorizationResult.Success());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class ListStreamReader<T>(IReadOnlyList<T> items) : IAsyncStreamReader<T>
    {
        private int _index = -1;
        public T Current => items[_index];

        public Task<bool> MoveNext(CancellationToken cancellationToken)
            => Task.FromResult(++_index < items.Count);
    }

    private sealed class FakeServerCallContext : ServerCallContext
    {
        private readonly Metadata _requestHeaders;

        public FakeServerCallContext(Guid ingestId, Guid repoId)
        {
            _requestHeaders = new Metadata
            {
                { "x-ingest-session-id", ingestId.ToString() },
                { "x-repo-id", repoId.ToString() }
            };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthentication();
            services.AddAuthorization();

            var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test"));
            UserState["__HttpContext"] = httpContext;
        }

        protected override string MethodCore => "Upload";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => _requestHeaders;
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options)
            => throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders)
            => Task.CompletedTask;
    }
}
