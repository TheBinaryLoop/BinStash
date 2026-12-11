// Copyright (C) Lukas Eßmann — AGPLv3 or later

using System.Reflection;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Auditing;
using BinStash.Core.Billing;
using BinStash.Core.Entities;
using BinStash.Core.Storage.Stats;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Endpoints;
using BinStash.Server.Services.ChunkStores;
using FluentAssertions;
using BinStash.Core.Traffic;
using BinStash.Server.Billing;
using BinStash.Server.Configuration;
using BinStash.Server.Services.Usage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BinStash.Server.Tests.Billing;

/// <summary>
/// The download handler now also writes an audit entry; these tests are about the egress
/// meter, so the trail is swallowed rather than asserted on here.
/// </summary>
file sealed class NoOpAuditLogWriter : IAuditLogWriter
{
    public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default) => Task.CompletedTask;
}

public class EgressMeterTests : IDisposable
{
    private readonly BinStashDbContext _db;
    private Guid _repoId;

    public EgressMeterTests()
    {
        var options = new DbContextOptionsBuilder<BinStashDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new BinStashDbContext(options);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task GetReleaseDownload_CallsRecordEgress_WithActualBytesWritten()
    {
        // Arrange
        var (tenantId, releaseId) = await SeedReleaseAsync();

        var meteringService = new SpyEgressMeteringService();
        var loggerFactory = NullLoggerFactory.Instance;

        // The handler is private static — invoke via reflection
        var method = typeof(ReleaseEndpoints).GetMethod(
            "GetReleaseDownloadAsync",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull("GetReleaseDownloadAsync must exist as a private static method");

        var httpContext = new DefaultHttpContext();
        var response = httpContext.Response;
        response.Body = new MemoryStream();

        // Act — StubChunkStoreService returns a package with one zero-length opaque artifact
        // so the handler reaches the streaming section and the egress metering call.
        var stubChunkStore = new StubChunkStoreService();
        var task = (Task<IResult>)method!.Invoke(null, [
            tenantId,
            _repoId,
            releaseId,
            null,           // component
            null,           // file
            null,           // target — unset, exercising the single-variant default path
            (Guid?)null,    // diffReleaseId
            response,
            _db,
            stubChunkStore,
            meteringService,
            new BufferedTrafficRecorder(),
            BuildQuotaGuard(),
            Options.Create(new BillingSettings()),
            new NoOpAuditLogWriter(),
            new BinStash.Server.Services.Releases.ReleaseDownloadFailures(new MemoryCache(new MemoryCacheOptions())),
            loggerFactory,
            CancellationToken.None
        ])!;

        await task;

        // Assert — RecordEgress called with correct tenantId and actual bytes written (> 0 from tar header)
        meteringService.Calls.Should().HaveCount(1);
        meteringService.Calls[0].TenantId.Should().Be(tenantId);
        meteringService.Calls[0].Bytes.Should().BeGreaterThan(0,
            "the tar.zst stream must contain at least the tar header bytes");
    }

    [Fact]
    public async Task GetReleaseDownload_WhenEgressNotAllowed_Returns402AndMetersNothing()
    {
        var (tenantId, releaseId) = await SeedReleaseAsync();
        var meteringService = new SpyEgressMeteringService();

        var (result, _) = await InvokeDownloadAsync(
            tenantId, releaseId, meteringService,
            BuildQuotaGuard(isEgressAllowed: false),
            new BillingSettings());

        var httpContext = new DefaultHttpContext();
        httpContext.RequestServices = BuildResultServices();
        httpContext.Response.Body = new MemoryStream();
        await result.ExecuteAsync(httpContext);

        httpContext.Response.StatusCode.Should().Be(402);
        meteringService.Calls.Should().BeEmpty(
            "a tenant that is out of plan must be refused before it is served a single byte");
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(16L)]
    [InlineData(0L)]
    public async Task GetReleaseDownload_MetersExactlyWhatItServed(long checkpointBytes)
    {
        var (tenantId, releaseId) = await SeedReleaseAsync();
        var meteringService = new SpyEgressMeteringService();

        var (_, servedBytes) = await InvokeDownloadAsync(
            tenantId, releaseId, meteringService, BuildQuotaGuard(),
            new BillingSettings { EgressMeterCheckpointBytes = checkpointBytes });

        meteringService.Calls.Should().OnlyContain(c => c.TenantId == tenantId);
        meteringService.Calls.Sum(c => c.Bytes).Should().Be(servedBytes,
            "however the stream is partitioned into meter events, the tenant is billed for exactly what was written to the response");
    }

    [Fact]
    public async Task GetReleaseDownload_WithCheckpointsDisabled_MetersExactlyOnce()
    {
        var (tenantId, releaseId) = await SeedReleaseAsync();
        var meteringService = new SpyEgressMeteringService();

        await InvokeDownloadAsync(
            tenantId, releaseId, meteringService,
            BuildQuotaGuard(),
            new BillingSettings { EgressMeterCheckpointBytes = 0 });

        meteringService.Calls.Should().ContainSingle("0 means report once, when the download ends");
    }

    [Fact]
    public async Task GetReleaseDownload_RecordsTheSameBytesAsEgressTraffic()
    {
        var (tenantId, releaseId) = await SeedReleaseAsync();
        var meteringService = new SpyEgressMeteringService();
        var traffic = new BufferedTrafficRecorder();

        await InvokeDownloadAsync(tenantId, releaseId, meteringService, BuildQuotaGuard(), new BillingSettings(), traffic);

        var delta = traffic.Drain().Should().ContainSingle().Subject;
        delta.TenantId.Should().Be(tenantId);
        delta.EgressBytes.Should().Be(meteringService.Calls.Sum(c => c.Bytes),
            "the operator's chart and the billing meter are fed from the same measurement");
        delta.IngressBytes.Should().Be(0);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task<(Guid TenantId, Guid ReleaseId)> SeedReleaseAsync()
    {
        var tenantId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var store = new ChunkStore("test-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/test" });
        var repo = new Repository { Name = "test-repo", ChunkStore = store, TenantId = tenantId };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, repoId);

        var release = new Release
        {
            Id = releaseId,
            Version = "1.0.0",
            RepoId = repoId,
            Repository = repo,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var variant = new ReleaseVariant
        {
            ReleaseId = releaseId,
            Release = release,
            TargetKey = ReleaseTarget.Default,
            ReleaseDefinitionChecksum = default,
            CreatedAt = DateTimeOffset.UtcNow,
            SerializerVersion = 0,
        };

        _db.ChunkStores.Add(store);
        _db.Repositories.Add(repo);
        _db.Releases.Add(release);
        _db.ReleaseVariants.Add(variant);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _repoId = repoId;
        return (tenantId, releaseId);
    }

    private async Task<(IResult Result, long ServedBytes)> InvokeDownloadAsync(Guid tenantId, Guid releaseId, IUsageMeteringService metering, TenantQuotaGuard quota, BillingSettings billingSettings, BufferedTrafficRecorder? traffic = null)
    {
        var method = typeof(ReleaseEndpoints).GetMethod(
            "GetReleaseDownloadAsync",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull("GetReleaseDownloadAsync must exist as a private static method");

        var httpContext = new DefaultHttpContext();
        var body = new MemoryStream();
        httpContext.Response.Body = body;

        var result = await (Task<IResult>)method!.Invoke(null, [
            tenantId,
            _repoId,
            releaseId,
            null,           // component
            null,           // file
            null,           // target — unset, exercising the single-variant default path
            (Guid?)null,    // diffReleaseId
            httpContext.Response,
            _db,
            new StubChunkStoreService(),
            metering,
            traffic ?? new BufferedTrafficRecorder(),
            quota,
            Options.Create(billingSettings),
            new NoOpAuditLogWriter(),
            new BinStash.Server.Services.Releases.ReleaseDownloadFailures(new MemoryCache(new MemoryCacheOptions())),
            NullLoggerFactory.Instance,
            CancellationToken.None
        ])!;

        return (result, body.Length);
    }

    private static IServiceProvider BuildResultServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddProblemDetails();
        return services.BuildServiceProvider();
    }

    private TenantQuotaGuard BuildQuotaGuard(bool isEgressAllowed = true)
        => new(new BillingLimitsCache(new StubBillingProvider(isEgressAllowed), new MemoryCache(new MemoryCacheOptions())), new TenantUsageService(_db), new NoOpAuditLogWriter());

    // -------------------------------------------------------------------------
    // Fakes
    // -------------------------------------------------------------------------

    private sealed class StubBillingProvider(bool isEgressAllowed) : IBillingProvider
    {
        public Task<IBillingLimits> GetLimitsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<IBillingLimits>(new StubLimits(isEgressAllowed));
    }

    private sealed class StubLimits(bool isEgressAllowed) : IBillingLimits
    {
        public bool IsStorageAllowed => true;
        public bool IsIngestAllowed => true;
        public bool IsEgressAllowed { get; } = isEgressAllowed;
        public long MaxStorageBytes => long.MaxValue;
    }

    private sealed class SpyEgressMeteringService : IUsageMeteringService
    {
        public List<(Guid TenantId, long Bytes)> Calls { get; } = [];

        public void RecordIngest(Guid tenantId, long bytes) { }
        public void RecordEgress(Guid tenantId, long bytes) => Calls.Add((tenantId, bytes));
        public Task RecordStorageSnapshotAsync(Guid tenantId, long bytes, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Returns a release package with one zero-length opaque artifact (no chunks) so the handler
    /// reaches the streaming section and the egress metering call.
    /// The file definition returns empty chunk data (varint 0 = no chunks).
    /// The artifact has Length=0 so no chunk retrieval is needed.
    /// </summary>
    private sealed class StubChunkStoreService : IChunkStoreService
    {
        // The content hash of the empty file. It used to be all zeros, which the download now
        // rightly refuses: it verifies every file it serves against its content hash.
        private static readonly Hash32 FakeHash = new(Blake3.Hasher.Hash([]).AsSpan());

        public Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(ChunkStore store, string chunkId, ReadOnlyMemory<byte> chunkData)
            => Task.FromResult((true, true, chunkData.Length));

        public Task<byte[]?> RetrieveChunkAsync(ChunkStore store, string chunkId)
            => Task.FromResult<byte[]?>(null);

        public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ChunkStore store, ReadOnlyMemory<byte> data)
            => Task.FromResult((true, FakeHash, true, data.Length));

        public Task<byte[]?> RetrieveFileDefinitionAsync(ChunkStore store, string fileHash)
        {
            // Return a valid FileDefinitionRecord with no chunks.
            var record = new FileDefinitionRecord
            {
                FileHash = FakeHash,
                FileLength = 0,
                ChunkHashes = [],
            };
            return Task.FromResult<byte[]?>(record.Serialize());
        }

        public Task<bool> StoreReleasePackageAsync(ChunkStore store, ReadOnlyMemory<byte> packageData)
            => Task.FromResult(true);

        public Task<byte[]?> RetrieveReleasePackageAsync(ChunkStore store, string packageId)
        {
            // Package with one zero-length opaque artifact so the handler reaches streaming
            var package = new ReleasePackage
            {
                OutputArtifacts =
                [
                    new OutputArtifact
                    {
                        Path = "test-component/test-file.bin",
                        ComponentName = "test-component",
                        Kind = OutputArtifactKind.File,
                        RequiresBytePerfectReconstruction = false,
                        Backing = new OpaqueBlobBacking
                        {
                            ContentHash = FakeHash,
                            Length = 0,  // zero-length file — no chunk retrieval needed
                        }
                    }
                ],
            };
            var bytes = BinStash.Core.Serialization.ReleasePackageSerializer.SerializeAsync(package).GetAwaiter().GetResult().Data;
            return Task.FromResult<byte[]?>(bytes);
        }

        public Task<bool> DeleteReleasePackageAsync(ChunkStore store, string packageId)
            => Task.FromResult(true);

        public Task<bool> RebuildStorageAsync(ChunkStore store)
            => Task.FromResult(true);

        public Task<bool> RebuildStorageWithProgressAsync(ChunkStore store, IProgress<bool> progress, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(ChunkStore store, IReadOnlyCollection<string> fileHashes)
            => Task.FromResult(new Dictionary<string, byte[]>());

        public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(ChunkStore store, IReadOnlyCollection<string> packageIds)
            => Task.FromResult(new Dictionary<string, byte[]>());

        public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync(ChunkStore store)
            => Task.FromResult(new ChunkStorePhysicalStats());
    }
}
