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
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Core.Storage.Stats;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Configuration;
using BinStash.Server.Endpoints;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Tests.Storage;
using FluentAssertions;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>
/// B4: damage the verify job finds inside an entry that is still indexed must lead to a repair.
/// The index-only checks a publish runs cannot see such damage, so before the verify job removed
/// catalogue rows a republish uploaded nothing and the release stayed broken. These run the job
/// against a real store, then the publish negotiation and upload endpoints against the same store.
/// </summary>
public sealed class ChunkStoreVerifyRepairTests : IDisposable
{
    private readonly StoreFixture _fx = new("binstash-verify-repair");
    private readonly BinStashDbContext _db;
    private readonly Guid _repoId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private ChunkStore _chunkStore = null!;
    private ObjectStore? _objectStore;

    public ChunkStoreVerifyRepairTests()
    {
        _db = new BinStashDbContext(new DbContextOptionsBuilder<BinStashDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
    }

    public void Dispose()
    {
        _db.Dispose();
        _objectStore?.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One file of three chunks in one bucket, catalogued and in a released variant.</summary>
    private sealed record Seeded(Hash32 FileHash, string Prefix, List<byte[]> Payloads)
    {
        public Hash32 Chunk(int i) => StoreFixture.HashOf(Payloads[i]);
    }

    /// <summary>
    /// Publishes one release and then flips a bit inside the payload of its first chunk — the
    /// older of three entries in its pack, so the entry stays indexed and only a read sees the damage.
    /// </summary>
    private async Task<Seeded> SeedWithCorruptChunkAsync(bool corruptFileDefinition = false)
    {
        var (prefix, payloads) = StoreFixture.PayloadsInOneBucket(3, payloadSize: 2048);
        var whole = payloads.SelectMany(static p => p).ToArray();
        var fileHash = StoreFixture.HashOf(whole);

        _chunkStore = new ChunkStore("verify-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = _fx.Root });
        var repo = new Repository { Name = "repo", ChunkStore = _chunkStore, TenantId = Guid.NewGuid() };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, _repoId);

        await using (var store = _fx.NewStore())
        {
            foreach (var p in payloads)
                await store.WriteChunkAsync(p);

            await store.WriteFileDefinitionAsync(new FileDefinitionRecord
            {
                FileHash = fileHash, FileLength = whole.Length, ChunkHashes = payloads.Select(StoreFixture.HashOf).ToList()
            }.Serialize());

            var (package, _) = await ReleasePackageSerializer.SerializeAsync(new ReleasePackage
            {
                Version = "1.0.0",
                OutputArtifacts =
                [
                    new OutputArtifact
                    {
                        Path = "bin/app.bin", ComponentName = "bin", Kind = OutputArtifactKind.File,
                        RequiresBytePerfectReconstruction = true,
                        Backing = new OpaqueBlobBacking { ContentHash = fileHash, Length = whole.Length }
                    }
                ]
            }, cancellationToken: Ct);
            var packageHash = await store.WriteReleasePackageAsync(package, Ct);

            var release = new Release { Id = Guid.NewGuid(), Version = "1.0.0", RepoId = _repoId, Repository = repo, CreatedAt = DateTimeOffset.UtcNow };
            _db.ChunkStores.Add(_chunkStore);
            _db.Repositories.Add(repo);
            _db.Releases.Add(release);
            _db.ReleaseVariants.Add(new ReleaseVariant
            {
                ReleaseId = release.Id, Release = release, TargetKey = ReleaseTarget.Default,
                ReleaseDefinitionChecksum = Hash32.FromHexString(packageHash), CreatedAt = DateTimeOffset.UtcNow, SerializerVersion = 0,
            });
        }

        foreach (var p in payloads)
            _db.Chunks.Add(new Chunk { Checksum = StoreFixture.HashOf(p), ChunkStoreId = _chunkStore.Id, Length = p.Length, CompressedLength = p.Length });
        _db.FileDefinitions.Add(new FileDefinition { Checksum = fileHash, ChunkStoreId = _chunkStore.Id, Length = whole.Length });
        _db.IngestSessions.Add(new IngestSession
        {
            Id = _sessionId, RepoId = _repoId, Repository = repo, State = IngestSessionState.InProgress,
            StartedAt = DateTimeOffset.UtcNow, LastUpdatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        await _db.SaveChangesAsync(Ct);

        if (corruptFileDefinition)
        {
            // The definition is the only entry of its pack: the newest, so opening the bucket drops
            // its log record and a read reports it as not indexed.
            var fp = fileHash.ToHexString()[..3];
            StoreFixture.FlipBit(Path.Combine(_fx.Root, "FileDefs", fp[..2], $"fileDefs{fp}-0.pack"), 21 + 10);
        }
        else
        {
            StoreFixture.FlipBit(_fx.PackPath(prefix, 0), 21 + 10);
        }

        _objectStore = _fx.NewStore();
        return new Seeded(fileHash, prefix, payloads);
    }

    private async Task<(BackgroundJob Job, ChunkStoreVerifyProgressData Progress, List<JsonElement> Details)> RunVerifyAsync(IChunkStoreStorage? storage = null, ChunkStoreVerifySettings? settings = null)
    {
        var job = new BackgroundJob
        {
            Id = Guid.NewGuid(),
            JobType = BackgroundJobTypes.ChunkStoreVerify,
            JobData = JsonSerializer.Serialize(new ChunkStoreVerifyJobData { ChunkStoreId = _chunkStore.Id }),
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.BackgroundJobs.Add(job);
        await _db.SaveChangesAsync(Ct);

        var service = new ChunkStoreVerifyService(_db, new FixedStorageFactory(storage ?? new LocalFolderChunkStoreStorage(_objectStore!)),
            new NullTopicEventSender(), Options.Create(settings ?? new ChunkStoreVerifySettings()), NullLogger<ChunkStoreVerifyService>.Instance);
        await service.ExecuteAsync(job.Id, Ct);

        var done = await _db.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id, Ct);
        var progress = JsonSerializer.Deserialize<ChunkStoreVerifyProgressData>(done.ProgressData!)!;
        var details = done.ErrorDetails is null ? [] : JsonSerializer.Deserialize<List<JsonElement>>(done.ErrorDetails)!;
        return (done, progress, details);
    }

    private static IEnumerable<string> Messages(IEnumerable<JsonElement> details, string kind)
        => details.Where(d => d.TryGetProperty(kind, out _)).Select(d => d.GetProperty(kind).GetString()!);

    private async Task<List<Hash32>> AskMissingAsync(string endpoint, params Hash32[] hashes)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ingest-Session-Id"] = _sessionId.ToString();
        context.Request.Body = new MemoryStream(ChecksumCompressor.TransposeCompress(hashes.Select(static h => h.GetBytes()).ToList()));

        var result = await InvokeEndpoint(endpoint, _repoId, _sessionId, context.Request, _db, ChunkStoreService(), NullLoggerFactory.Instance);
        var bytes = result.Should().BeOfType<FileContentHttpResult>().Which.FileContents.ToArray();
        return (await ChecksumCompressor.TransposeDecompressHashesAsync(new MemoryStream(bytes))).ToList();
    }

    private ChunkStoreService ChunkStoreService() => new(new FixedStorageFactory(new LocalFolderChunkStoreStorage(_objectStore!)));

    private static Task<IResult> InvokeEndpoint(string name, params object?[] args)
    {
        var method = typeof(IngestSessionEndpoints).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return (Task<IResult>)method!.Invoke(null, args)!;
    }

    [Fact]
    public async Task Verify_removes_the_row_of_a_corrupt_indexed_chunk_so_a_republish_uploads_and_repairs_it()
    {
        var seeded = await SeedWithCorruptChunkAsync();
        var corrupt = seeded.Chunk(0);
        var allChunks = Enumerable.Range(0, 3).Select(seeded.Chunk).ToArray();

        // The bug: the publish-time checks are index-only, so they cannot see the damage.
        (await AskMissingAsync("GetMissingFileDefinitionsAsync", seeded.FileHash)).Should().BeEmpty();
        (await AskMissingAsync("GetMissingChunksAsync", allChunks)).Should().BeEmpty();

        var (job, progress, details) = await RunVerifyAsync();

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        progress.BadObjects.Should().Be(1);
        progress.AffectedReleases.Should().Be(1);
        progress.CatalogueRowsRemoved.Should().Be(1);
        var errors = Messages(details, "Error").ToList();
        errors[0].Should().StartWith("1 catalogue row(s) removed (1 chunk(s), 0 file definition(s))").And.Contain("republish");
        errors.Should().Contain(e => e.StartsWith("affected release '1.0.0'") && e.Contains("in repository 'repo'") && e.Contains(corrupt.ToHexString()));
        (await _db.Chunks.AnyAsync(c => c.Checksum == corrupt, Ct)).Should().BeFalse();
        (await _db.Chunks.CountAsync(Ct)).Should().Be(2, "only the damaged chunk is forgotten");
        (await _db.FileDefinitions.CountAsync(Ct)).Should().Be(1, "the definition itself is intact");

        // The republish: the unchanged file and the damaged chunk are now asked for.
        (await AskMissingAsync("GetMissingFileDefinitionsAsync", seeded.FileHash)).Should().Equal(seeded.FileHash);
        (await AskMissingAsync("GetMissingChunksAsync", allChunks)).Should().Equal(corrupt);

        var upload = await InvokeEndpoint("UploadChunkAsync", _repoId, _sessionId, corrupt.ToHexString(), _db,
            new MemoryStream(seeded.Payloads[0]), ChunkStoreService(), new GcQuarantineService(_db, NullLogger<GcQuarantineService>.Instance));
        upload.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(200);

        (await _objectStore!.ReadChunkAsync(corrupt.ToHexString())).Should().Equal(seeded.Payloads[0], "the upload appended a fresh copy and repointed the index");
        (await _db.Chunks.AnyAsync(c => c.Checksum == corrupt, Ct)).Should().BeTrue();

        // Verify again: the superseded copy is a warning, not a failure, and costs nothing.
        var (again, againProgress, againDetails) = await RunVerifyAsync();

        again.Status.Should().Be(BackgroundJobStatus.Completed);
        againProgress.BadObjects.Should().Be(0);
        againProgress.AffectedReleases.Should().Be(0);
        againProgress.CatalogueRowsRemoved.Should().Be(0);
        Messages(againDetails, "Error").Should().BeEmpty();
        Messages(againDetails, "Warning").Should().Contain(w => w.StartsWith("DamagedRange") && w.Contains("not referenced by the index"))
            .And.Contain(w => w.Contains("no action is needed"));
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
    }

    public static TheoryData<string> TransientErrors => ["io", "incomplete-index", "unauthorized"];

    [Theory]
    [MemberData(nameof(TransientErrors))]
    public async Task A_confirming_read_that_fails_without_proving_damage_removes_nothing(string error)
    {
        var seeded = await SeedWithCorruptChunkAsync();
        var corrupt = seeded.Chunk(0);
        Exception transient = error switch
        {
            "io" => new IOException("The process cannot access the file because it is being used by another process."),
            "incomplete-index" => new IncompleteIndexException("segment not loaded"),
            _ => new UnauthorizedAccessException("Access denied"),
        };

        var (job, progress, details) = await RunVerifyAsync(
            new FailingReadStorage(new LocalFolderChunkStoreStorage(_objectStore!), corrupt.ToHexString(), transient));

        job.Status.Should().Be(BackgroundJobStatus.Failed, "the damage the scan found is still there");
        progress.BadObjects.Should().Be(1);
        progress.CatalogueRowsRemoved.Should().Be(0);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
        Messages(details, "Error").Should().Contain(e => e.StartsWith($"catalogue row kept for chunk {corrupt.ToHexString()}") && e.Contains("verify again"))
            .And.Contain(e => e.StartsWith("affected release '1.0.0'"));
    }

    /// <summary>
    /// "Not in the index" in a bucket whose index is known to be incomplete proves nothing: the
    /// object may sit behind the part of the index that did not load.
    /// </summary>
    [Fact]
    public async Task Not_in_the_index_of_a_degraded_bucket_removes_nothing()
    {
        var seeded = await SeedWithCorruptChunkAsync();
        var corrupt = seeded.Chunk(0);

        var (job, progress, details) = await RunVerifyAsync(
            new FailingReadStorage(new LocalFolderChunkStoreStorage(_objectStore!), corrupt.ToHexString(), new KeyNotFoundException("not indexed"))
            {
                ExtraFinding = new StoreVerifyFinding($"chunks/{seeded.Prefix}", StoreVerifyFindingKinds.DegradedBucket, null, null, "segment did not load")
            });

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        progress.CatalogueRowsRemoved.Should().Be(0);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
        Messages(details, "Error").Should().Contain(e => e.StartsWith($"catalogue row kept for chunk {corrupt.ToHexString()}") && e.Contains("run a rebuild"));
    }

    [Fact]
    public async Task A_chunk_that_reads_back_intact_keeps_its_row()
    {
        var seeded = await SeedWithCorruptChunkAsync();
        var corrupt = seeded.Chunk(0);

        var (_, progress, details) = await RunVerifyAsync(
            new FailingReadStorage(new LocalFolderChunkStoreStorage(_objectStore!), corrupt.ToHexString(), null, seeded.Payloads[0]));

        progress.CatalogueRowsRemoved.Should().Be(0);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
        Messages(details, "Error").Should().Contain(e => e.Contains("reads back intact"));
    }

    [Fact]
    public async Task Verify_removes_the_row_of_a_damaged_file_definition_so_a_republish_resends_it()
    {
        var seeded = await SeedWithCorruptChunkAsync(corruptFileDefinition: true);

        (await AskMissingAsync("GetMissingFileDefinitionsAsync", seeded.FileHash)).Should().BeEquivalentTo([seeded.FileHash],
            "files/missing reads catalogued definitions, so it already sees this one");
        _db.FileDefinitions.Add(new FileDefinition { Checksum = seeded.FileHash, ChunkStoreId = _chunkStore.Id, Length = seeded.Payloads.Sum(static p => p.Length) });
        await _db.SaveChangesAsync(Ct);

        var (job, progress, details) = await RunVerifyAsync();

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        progress.CatalogueRowsRemoved.Should().Be(1);
        (await _db.FileDefinitions.CountAsync(Ct)).Should().Be(0);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3, "the chunks are intact");
        Messages(details, "Error").First().Should().StartWith("1 catalogue row(s) removed (0 chunk(s), 1 file definition(s))");
        Messages(details, "Error").Should().Contain(e => e.StartsWith("affected release '1.0.0'") && e.Contains(seeded.FileHash.ToHexString()));
    }

    /// <summary>
    /// Storage that went away mid-run (an unmounted volume, a wrong path) fails every read of the
    /// objects in it. That is not data loss, and must not strip their rows.
    /// </summary>
    [Theory]
    [InlineData("missing-root", "the store root")]
    [InlineData("missing-bucket-directory", "the bucket directory")]
    [InlineData("empty-bucket-directory", "is empty")]
    public async Task Storage_that_is_not_there_removes_nothing(string situation, string expected)
    {
        var seeded = await SeedWithCorruptChunkAsync();
        var corrupt = seeded.Chunk(0);

        var elsewhere = Path.Combine(_fx.Root, "elsewhere");
        if (situation != "missing-root")
            Directory.CreateDirectory(Path.Combine(elsewhere, "Chunks"));
        if (situation == "empty-bucket-directory")
            Directory.CreateDirectory(Path.Combine(elsewhere, "Chunks", seeded.Prefix[..2]));

        Exception error = situation == "missing-root"
            ? new DirectoryNotFoundException("Could not find a part of the path.")
            : new FileNotFoundException("pack file missing");

        var (job, progress, details) = await RunVerifyAsync(
            new FailingReadStorage(new LocalFolderChunkStoreStorage(_objectStore!), corrupt.ToHexString(), error)
            {
                Availability = bucket => ObjectStore.WhyBucketUnavailable(elsewhere, bucket)
            });

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        progress.CatalogueRowsRemoved.Should().Be(0);
        (await _db.Chunks.CountAsync(Ct)).Should().Be(3);
        var errors = Messages(details, "Error").ToList();
        errors.Should().Contain(e => e.StartsWith("1 damaged-looking object(s) kept their catalogue rows") && e.Contains(expected) && e.Contains("Check the storage"));
        errors.Should().Contain(e => e.StartsWith($"catalogue row kept for chunk {corrupt.ToHexString()}") && e.Contains("not available"));
    }

    [Theory]
    [InlineData(0, 0.01, 50, "0, row removal is disabled")]
    [InlineData(1000, 0.1, 0, "% of the")]
    public async Task A_run_over_the_removal_limit_removes_nothing_and_asks_to_check_the_storage(int max, double fraction, int floor, string limit)
    {
        var seeded = await SeedWithCorruptChunkAsync();

        var (job, progress, details) = await RunVerifyAsync(settings: new ChunkStoreVerifySettings
        {
            MaxCatalogueRowsRemovedPerRun = max, MaxCatalogueRowsRemovedFraction = fraction, FractionLimitAppliesAbove = floor
        });

        job.Status.Should().Be(BackgroundJobStatus.Failed);
        progress.CatalogueRowsRemoved.Should().Be(0);
        (await _db.Chunks.AnyAsync(c => c.Checksum == seeded.Chunk(0), Ct)).Should().BeTrue();
        Messages(details, "Error").First().Should().StartWith("Refusing to remove 1 catalogue row(s) in one run").And.Contain(limit)
            .And.Contain("Check the storage").And.Contain("Nothing was removed");
    }

    [Fact]
    public void The_default_limits_let_a_small_store_repair_a_single_object()
    {
        var service = new ChunkStoreVerifyService(_db, new FixedStorageFactory(null!), new NullTopicEventSender(),
            Options.Create(new ChunkStoreVerifySettings()), NullLogger<ChunkStoreVerifyService>.Instance);

        service.RemovalLimitExceeded(1, entriesVerified: 4).Should().BeNull();
        service.RemovalLimitExceeded(50, entriesVerified: 100).Should().BeNull("the share limit only applies above 50 objects");
        service.RemovalLimitExceeded(51, entriesVerified: 100).Should().NotBeNull();
        service.RemovalLimitExceeded(999, entriesVerified: 1_000_000).Should().BeNull();
        service.RemovalLimitExceeded(1001, entriesVerified: 10_000_000).Should().Be("1000 per run");
    }

    [Fact]
    public void Bucket_availability_checks_root_category_and_bucket_directory()
    {
        var root = Path.Combine(_fx.Root, "availability");
        ObjectStore.WhyBucketUnavailable(root, "chunks/abc").Should().Contain("the store root");

        Directory.CreateDirectory(Path.Combine(root, "FileDefs"));
        ObjectStore.WhyBucketUnavailable(root, "chunks/abc").Should().Contain("the store directory");
        ObjectStore.WhyBucketUnavailable(root, "fileDefs/abc").Should().Contain("the bucket directory").And.Contain("does not exist");

        var bucket = Directory.CreateDirectory(Path.Combine(root, "FileDefs", "ab")).FullName;
        ObjectStore.WhyBucketUnavailable(root, "fileDefs/abc").Should().Contain("is empty");

        File.WriteAllBytes(Path.Combine(bucket, "fileDefsabc.log"), [1]);
        ObjectStore.WhyBucketUnavailable(root, "fileDefs/abc").Should().BeNull("a pack missing next to its siblings is an individual loss");
        ObjectStore.WhyBucketUnavailable(root, "nonsense").Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreVerifyFindingKinds.DamagedRange, true, false)]
    [InlineData(StoreVerifyFindingKinds.DamagedRange, false, true)]
    [InlineData(StoreVerifyFindingKinds.PendingTailRepair, false, false)]
    [InlineData(StoreVerifyFindingKinds.CorruptObject, true, true)]
    [InlineData(StoreVerifyFindingKinds.DegradedBucket, true, true)]
    [InlineData(StoreVerifyFindingKinds.UnkeyableEntry, true, true)]
    public void Only_findings_that_hold_nothing_anyone_needs_are_warnings(string kind, bool releasesWalked, bool failure)
    {
        ChunkStoreVerifyService.IsFailure([new StoreVerifyFinding("chunks/abc", kind, null, null, "x")], 0, releasesWalked).Should().Be(failure);
    }

    [Fact]
    public void An_affected_release_always_fails_the_job()
        => ChunkStoreVerifyService.IsFailure([], affectedReleases: 1, releasesWalked: true).Should().BeTrue();

    // -------------------------------------------------------------------------
    // Fakes

    private sealed class FixedStorageFactory(IChunkStoreStorage storage) : IChunkStoreStorageFactory
    {
        public IChunkStoreStorage Create(ChunkStore store) => storage;
    }

    private sealed class NullTopicEventSender : ITopicEventSender
    {
        public ValueTask SendAsync<TMessage>(string topicName, TMessage message, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The real store, except that reading <paramref name="hashHex"/> throws <paramref name="error"/>
    /// (or, without one, returns <paramref name="intact"/>), as a sharing violation or a repair
    /// racing the job would.
    /// </summary>
    private sealed class FailingReadStorage(IChunkStoreStorage inner, string hashHex, Exception? error, byte[]? intact = null) : IChunkStoreStorage
    {
        /// <summary>Added to the report of its bucket, as a degraded bucket reports itself.</summary>
        public StoreVerifyFinding? ExtraFinding { get; init; }

        public Task<byte[]?> RetrieveChunkAsync(string key)
        {
            if (!string.Equals(key, hashHex, StringComparison.OrdinalIgnoreCase))
                return inner.RetrieveChunkAsync(key);
            return error is not null ? Task.FromException<byte[]?>(error) : Task.FromResult<byte[]?>(intact);
        }

        public Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(string key, ReadOnlyMemory<byte> data) => inner.StoreChunkAsync(key, data);
        public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ReadOnlyMemory<byte> recordBlob) => inner.StoreFileDefinitionAsync(recordBlob);
        public Task<byte[]?> RetrieveFileDefinitionAsync(string fileHashHex) => inner.RetrieveFileDefinitionAsync(fileHashHex);
        public Task<bool> StoreReleasePackageAsync(ReadOnlyMemory<byte> packageData) => inner.StoreReleasePackageAsync(packageData);
        public Task<byte[]?> RetrieveReleasePackageAsync(string key) => inner.RetrieveReleasePackageAsync(key);
        public Task<bool> DeleteReleasePackageAsync(string packageId) => inner.DeleteReleasePackageAsync(packageId);
        public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(IReadOnlyCollection<string> fileHashHexes) => inner.RetrieveFileDefinitionsAsync(fileHashHexes);
        public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(IReadOnlyCollection<string> packageIds) => inner.RetrieveReleasePackagesAsync(packageIds);
        public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync() => inner.GetPhysicalStatsAsync();
        public Task<bool> RebuildStorageAsync() => inner.RebuildStorageAsync();
        public Task<bool> RebuildStorageWithProgressAsync(IProgress<bool> progress, CancellationToken cancellationToken) => inner.RebuildStorageWithProgressAsync(progress, cancellationToken);
        public IReadOnlyList<string> LastRebuildFailures => inner.LastRebuildFailures;
        public Task VerifyAsync(IProgress<StoreVerifyBucketReport> progress, CancellationToken cancellationToken)
            => inner.VerifyAsync(new Inject(progress, ExtraFinding), cancellationToken);

        private sealed class Inject(IProgress<StoreVerifyBucketReport> target, StoreVerifyFinding? extra) : IProgress<StoreVerifyBucketReport>
        {
            public void Report(StoreVerifyBucketReport value)
                => target.Report(extra is not null && extra.Bucket == value.Bucket
                    ? value with { Findings = [extra, .. value.Findings] }
                    : value);
        }
        public Task<bool> ContainsChunkAsync(string key) => inner.ContainsChunkAsync(key);
        public Task<IReadOnlyList<Hash32>> FindChunksNotStoredAsync(IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken) => inner.FindChunksNotStoredAsync(hashes, cancellationToken);
        public Task<Dictionary<string, object>> GetStorageStatsAsync() => inner.GetStorageStatsAsync();
        public IChunkStoreGarbageCollector? GarbageCollector => inner.GarbageCollector;

        /// <summary>Replaces the store's own availability answer, to simulate storage that went away.</summary>
        public Func<string, string?>? Availability { get; init; }

        public string? WhyBucketUnavailable(string bucket) => Availability is { } a ? a(bucket) : inner.WhyBucketUnavailable(bucket);
    }
}
