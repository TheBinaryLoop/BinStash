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

using System.Reflection;
using System.Text.Json;
using BinStash.Contracts.ChunkStore;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Auditing;
using BinStash.Core.Billing.NoOp;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Ingestion;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Core.Traffic;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Billing;
using BinStash.Server.Endpoints;
using BinStash.Server.Services.Billing;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Usage;
using BinStash.Server.Tests.Storage;
using FluentAssertions;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>A file of a test release: its path and exact bytes.</summary>
internal sealed record TestFile(string Path, byte[] Content)
{
    /// <summary>Fixed 1 KiB chunks: the server does not care how a client chunked.</summary>
    public List<byte[]> Chunks() => Content.Chunk(1024).Select(static c => c.ToArray()).ToList();

    public Hash32 Hash => StoreFixture.HashOf(Content);
}

/// <summary>A clock a test moves forward instead of waiting.</summary>
internal sealed class TestClock : TimeProvider
{
    public TimeSpan Offset { get; set; }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
}

/// <summary>
/// A real on-disk store, an in-memory catalogue, the real ingest endpoints and the real garbage
/// collector, sharing one <see cref="GcIngestCoordinator"/> as they do in the server. Every call
/// uses its own <see cref="BinStashDbContext"/>, as separate requests do.
/// </summary>
internal sealed class GcHarness : IDisposable
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Dictionary<string, List<TestFile>> _published = new(StringComparer.Ordinal);

    public GcHarness(string name, long maxPackSize = 2048)
    {
        Fx = new StoreFixture(name);
        Store = Fx.NewStore(maxPackSize);
        Storage = new LocalFolderChunkStoreStorage(Store);

        ChunkStoreEntity = new ChunkStore("gc-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = Fx.Root });
        using var db = NewDb();
        var repo = new Repository { Name = "repo", ChunkStore = ChunkStoreEntity, TenantId = TenantId };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, RepoId);
        db.ChunkStores.Add(ChunkStoreEntity);
        db.Repositories.Add(repo);
        db.SaveChanges();
    }

    public void Dispose()
    {
        Store.Dispose();
        Fx.Dispose();
    }

    public StoreFixture Fx { get; }
    public ObjectStore Store { get; }
    public IChunkStoreStorage Storage { get; }
    public ChunkStore ChunkStoreEntity { get; }
    public Guid StoreId => ChunkStoreEntity.Id;
    public Guid RepoId { get; } = Guid.NewGuid();
    public Guid TenantId { get; } = Guid.NewGuid();
    public GcIngestCoordinator Coordinator { get; } = new();
    public TestClock Clock { get; } = new();

    /// <summary>Wraps the chunk-store service the endpoints use, e.g. to pause a write.</summary>
    public Func<IChunkStoreService, IChunkStoreService> WrapService { get; set; } = static s => s;

    /// <summary>Settings for the runs; retention at its default of 24 h.</summary>
    /// <remarks>No free-space reserve: the budget would otherwise depend on how full the test machine's disk is.</remarks>
    public GarbageCollectionOptions Options { get; } = new() { ObsoletePackDrainWindow = TimeSpan.Zero, MinimumPackGarbageRatio = 0, CompactionFreeSpaceReserveFraction = 0 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public BinStashDbContext NewDb()
        => new(new DbContextOptionsBuilder<BinStashDbContext>().UseInMemoryDatabase(_dbName).Options);

    public IChunkStoreService ChunkStoreService() => WrapService(new ChunkStoreService(new FixedStorageFactory(Storage)));

    private GcQuarantineService Quarantine(BinStashDbContext db) => new(db, NullLogger<GcQuarantineService>.Instance, Coordinator);

    // -------------------------------------------------------------------------
    // Ingest, through the real endpoints, the way the CLI drives them

    public async Task<Guid> OpenSessionAsync(string? version = null)
    {
        await using var db = NewDb();
        var session = new IngestSession
        {
            Id = Guid.NewGuid(), RepoId = RepoId, State = IngestSessionState.InProgress, IntendedRelease = version,
            StartedAt = DateTimeOffset.UtcNow, LastUpdatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        };
        db.IngestSessions.Add(session);
        await db.SaveChangesAsync(Ct);
        return session.Id;
    }

    /// <summary>Asks what is missing and uploads exactly that, as the CLI does. Does not finalize.</summary>
    public async Task UploadAsync(Guid session, IReadOnlyList<TestFile> files)
    {
        var missingFiles = (await AskMissingAsync("GetMissingFileDefinitionsAsync", session, files.Select(static f => f.Hash).Distinct())).ToHashSet();
        var toSend = files.Where(f => missingFiles.Contains(f.Hash)).DistinctBy(static f => f.Hash).ToList();
        if (toSend.Count == 0)
            return;

        var chunks = toSend.SelectMany(static f => f.Chunks()).DistinctBy(StoreFixture.HashOf).ToList();
        var missingChunks = (await AskMissingAsync("GetMissingChunksAsync", session, chunks.Select(StoreFixture.HashOf))).ToHashSet();
        var upload = chunks.Where(c => missingChunks.Contains(StoreFixture.HashOf(c))).ToList();
        if (upload.Count > 0)
            await UploadChunksAsync(session, upload);

        var batch = toSend.Select(f => new KeyValuePair<Hash32, (List<Hash32>, long)>(f.Hash, (f.Chunks().Select(StoreFixture.HashOf).ToList(), (long)f.Content.Length))).ToList();
        var body = await FileDefinitionBatchCodec.EncodeAsync(batch, Ct);

        await using var db = NewDb();
        var result = await Invoke("UploadFileDefinitionsBatchAsync", RepoId, session, db, ChunkStoreService(), Quarantine(db), NullLoggerFactory.Instance, Request(session, body));
        StatusOf(result).Should().Be(201, "the file definitions upload must succeed");
    }

    public async Task UploadChunksAsync(Guid session, IReadOnlyList<byte[]> chunks)
    {
        await using var db = NewDb();
        var dtos = chunks.Select(static c => new ChunkUploadDto { Checksum = StoreFixture.HashOf(c).ToHexString(), Data = c }).ToList();
        var result = await Invoke("UploadChunksBatchAsync", RepoId, session, dtos, db, ChunkStoreService(), Quarantine(db), new BufferedTrafficRecorder(), Request(session));
        StatusOf(result).Should().Be(200, "the chunk upload must succeed");
    }

    /// <summary>Uploads chunks over gRPC, the transport the CLI uses; committed per 64-chunk batch.</summary>
    public async Task UploadChunksGrpcAsync(Guid session, IReadOnlyList<byte[]> chunks)
    {
        await using var db = NewDb();
        var service = new BinStash.Server.Grpc.IngestGrpcService(db, ChunkStoreService(), new Ingest.IngestContentValidationTests.AllowAllAuthorizationService(),
            new Ingest.IngestContentValidationTests.NoOpMetering(), new BufferedTrafficRecorder(), Quarantine(db), NullLogger<BinStash.Server.Grpc.IngestGrpcService>.Instance);
        await service.UploadChunks(
            new Ingest.IngestContentValidationTests.ListStreamReader<BinStash.Grpc.UploadChunkRequest>(chunks.Select(static c => new BinStash.Grpc.UploadChunkRequest
            {
                Checksum = Google.Protobuf.ByteString.CopyFrom(StoreFixture.HashOf(c).GetBytes()),
                Data = Google.Protobuf.ByteString.CopyFrom(c)
            }).ToList()),
            new Ingest.IngestContentValidationTests.FakeServerCallContext(session, RepoId));
    }

    /// <summary>Finalizes <paramref name="session"/> as release <paramref name="version"/>; returns the HTTP status.</summary>
    public async Task<int> FinalizeAsync(Guid session, string version, IReadOnlyList<TestFile> files)
    {
        var package = new ReleasePackage
        {
            Version = version,
            OutputArtifacts = files.Select(static f => new OutputArtifact
            {
                Path = f.Path, ComponentName = "bin", Kind = OutputArtifactKind.File, RequiresBytePerfectReconstruction = true,
                Backing = new OpaqueBlobBacking { ContentHash = f.Hash, Length = f.Content.Length }
            }).ToList()
        };
        var rdef = (await ReleasePackageSerializer.SerializeAsync(package, cancellationToken: Ct)).Data;

        var context = new DefaultHttpContext();
        context.Request.ContentType = "multipart/form-data; boundary=test";
        context.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
            new FormFileCollection
            {
                new FormFile(new MemoryStream(rdef), 0, rdef.Length, "releaseDefinition", "release.rdef")
                {
                    Headers = new HeaderDictionary(), ContentType = "application/x-bs-rdef"
                }
            });

        await using var db = NewDb();
        var audit = new NullAuditWriter();
        var quota = new TenantQuotaGuard(new BillingLimitsCache(new NoOpBillingProvider(), new MemoryCache(new MemoryCacheOptions())), new TenantUsageService(db), audit);
        var result = await Invoke("FinalizeIngestSessionAsync", RepoId, session, db, ChunkStoreService(), Quarantine(db), audit, quota,
            new TenantFootprintRefreshQueue(), context.Request, NullLoggerFactory.Instance);

        var status = StatusOf(result);
        if (status == 201)
            _published[version] = files.ToList();
        return status;
    }

    /// <summary>Uploads and finalizes in one go, asserting success.</summary>
    public async Task PublishAsync(string version, IReadOnlyList<TestFile> files)
    {
        var session = await OpenSessionAsync(version);
        await UploadAsync(session, files);
        (await FinalizeAsync(session, version, files)).Should().Be(201, $"publishing {version} must succeed");
    }

    private async Task<List<Hash32>> AskMissingAsync(string endpoint, Guid session, IEnumerable<Hash32> hashes)
    {
        await using var db = NewDb();
        var body = ChecksumCompressor.TransposeCompress(hashes.Select(static h => h.GetBytes()).ToList());
        var result = await Invoke(endpoint, RepoId, session, Request(session, body), db, ChunkStoreService(), NullLoggerFactory.Instance);
        var bytes = result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult>().Which.FileContents.ToArray();
        return (await ChecksumCompressor.TransposeDecompressHashesAsync(new MemoryStream(bytes))).ToList();
    }

    private static HttpRequest Request(Guid session, byte[]? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ingest-Session-Id"] = session.ToString();
        if (body is not null)
            context.Request.Body = new MemoryStream(body);
        return context.Request;
    }

    private static Task<IResult> Invoke(string name, params object?[] args)
    {
        var method = typeof(IngestSessionEndpoints).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return (Task<IResult>)method!.Invoke(null, args)!;
    }

    private static int StatusOf(IResult result) => result switch
    {
        IStatusCodeHttpResult { StatusCode: { } code } => code,
        _ => 200
    };

    // -------------------------------------------------------------------------
    // Garbage collection

    /// <summary>Runs one collection to completion and returns the finished job and its progress.</summary>
    public async Task<(BackgroundJob Job, ChunkStoreGcProgressData Progress)> CollectAsync(
        double? retentionHours = null, bool dryRun = false, bool skipReclaim = false, Func<GcPhasePoint, GcBucketId?, Task>? hook = null)
    {
        var job = new BackgroundJob
        {
            Id = Guid.NewGuid(),
            JobType = BackgroundJobTypes.ChunkStoreGc,
            JobData = JsonSerializer.Serialize(new ChunkStoreGcJobData { ChunkStoreId = StoreId, DryRun = dryRun, SkipReclaim = skipReclaim, RetentionHoursOverride = retentionHours }),
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var db = NewDb())
        {
            db.BackgroundJobs.Add(job);
            await db.SaveChangesAsync(Ct);
        }

        var service = NewGcService();
        service.PhaseHook = hook;
        await service.ExecuteAsync(job.Id, Ct);

        await using var check = NewDb();
        var done = await check.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id, Ct);
        var progress = JsonSerializer.Deserialize<ChunkStoreGcProgressData>(done.ProgressData!)!;
        TestContext.Current.TestOutputHelper?.WriteLine($"GC {done.Status}: {done.ProgressData} {done.ErrorDetails}");
        return (done, progress);
    }

    /// <summary>
    /// Runs collections until one reclaims nothing more and has nothing deferred, and returns how
    /// many objects they reclaimed in total.
    /// </summary>
    public async Task<long> CollectUntilSettledAsync(int maxRuns = 4)
    {
        long total = 0;
        for (var i = 0; i < maxRuns; i++)
        {
            var (job, progress) = await CollectAsync();
            job.Status.Should().Be(BackgroundJobStatus.Completed);
            total += progress.ReclaimedObjects;
            if (progress.DeferredObjects == 0 && progress.PacksSealed == 0)
                return total;
        }

        return total;
    }

    public ChunkStoreGcService NewGcService(GarbageCollectionOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewDb());
        services.AddSingleton<IChunkStoreStorageFactory>(new FixedStorageFactory(Storage));
        return new ChunkStoreGcService(services.BuildServiceProvider(), Microsoft.Extensions.Options.Options.Create(options ?? Options),
            new NullTopicEventSender(), NullLogger<ChunkStoreGcService>.Instance, Coordinator, Clock);
    }

    /// <summary>Moves the collector's clock past the retention window.</summary>
    public void PassRetention() => Clock.Offset += Options.RetentionWindow + TimeSpan.FromHours(1);

    // -------------------------------------------------------------------------
    // Checks

    /// <summary>
    /// Downloads every published release the way the server serves it — release definition, file
    /// definitions, chunks, all content-verified by the store — and compares each file byte for
    /// byte (and by SHA-256) with what was published.
    /// </summary>
    public async Task AssertEveryReleaseInstallsIdenticallyAsync()
    {
        await using var db = NewDb();
        foreach (var (version, files) in _published)
        {
            var variant = await db.ReleaseVariants.Include(v => v.Release).SingleAsync(v => v.Release.Version == version, Ct);
            var rdef = await Store.ReadReleasePackageAsync(variant.ReleaseDefinitionChecksum.ToHexString());
            var (package, _) = await ReleasePackageSerializer.DeserializeAsync(new MemoryStream(rdef), Ct);

            package.OutputArtifacts.Should().HaveCount(files.Count, $"release {version}");
            foreach (var artifact in package.OutputArtifacts)
            {
                var expected = files.Single(f => f.Path == artifact.Path).Content;
                var backing = artifact.Backing.Should().BeOfType<OpaqueBlobBacking>().Subject;
                var definition = FileDefinitionRecord.Deserialize(await Store.ReadFileDefinitionBlobAsync(backing.ContentHash!.Value));

                using var assembled = new MemoryStream();
                foreach (var chunk in definition.ChunkHashes)
                    assembled.Write(await Store.ReadChunkAsync(chunk.ToHexString()));

                System.Security.Cryptography.SHA256.HashData(assembled.ToArray()).Should().Equal(System.Security.Cryptography.SHA256.HashData(expected),
                    $"{version}:{artifact.Path} must install byte-identical");
            }
        }
    }

    public async Task<bool> IsIndexedAsync(Hash32 chunk) => await Store.ContainsChunkAsync(chunk.ToHexString());

    public async Task<List<ChunkStoreGcTombstone>> TombstonesAsync()
    {
        await using var db = NewDb();
        return await db.ChunkStoreGcTombstones.AsNoTracking().ToListAsync(Ct);
    }

    public async Task<bool> HasChunkRowAsync(Hash32 chunk)
    {
        await using var db = NewDb();
        return await db.Chunks.AnyAsync(c => c.Checksum == chunk, Ct);
    }

    public static TestFile RandomFile(string path, int length, int? seed = null)
    {
        var bytes = new byte[length];
        (seed is { } s ? new Random(s) : Random.Shared).NextBytes(bytes);
        return new TestFile(path, bytes);
    }

    // -------------------------------------------------------------------------
    // Fakes

    internal sealed class FixedStorageFactory(IChunkStoreStorage storage) : IChunkStoreStorageFactory
    {
        public IChunkStoreStorage Create(ChunkStore store) => storage;
    }

    private sealed class NullTopicEventSender : ITopicEventSender
    {
        public ValueTask SendAsync<TMessage>(string topicName, TMessage message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }

    private sealed class NullAuditWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default) => Task.CompletedTask;
    }
}
