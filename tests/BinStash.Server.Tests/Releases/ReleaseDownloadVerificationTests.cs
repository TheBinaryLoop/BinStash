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
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Auditing;
using BinStash.Core.Billing;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Stats;
using BinStash.Core.Traffic;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Billing;
using BinStash.Server.Configuration;
using BinStash.Server.Endpoints;
using BinStash.Server.Middlewares;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Releases;
using BinStash.Server.Services.Usage;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Releases;

/// <summary>
/// The download endpoint verifies every file it serves against its content hash, and a failure
/// is never presented to the client as a successful (short or wrong) download: before the first
/// byte it is an error status, after it the connection is aborted (F10 in
/// docs/data-integrity-assessment.md).
/// </summary>
public sealed class ReleaseDownloadVerificationTests : IDisposable
{
    private readonly BinStashDbContext _db;

    public ReleaseDownloadVerificationTests()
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

    /// <summary>A file as the download sees it: the hash the release names, and the chunks its definition lists.</summary>
    private sealed record ServedFile(string Name, Hash32 FileHash, long Length, IReadOnlyList<byte[]> Chunks);

    private static ServedFile ValidFile(string name, params int[] chunkSizes)
    {
        var chunks = chunkSizes.Select(RandomBytes).ToList();
        var whole = chunks.SelectMany(c => c).ToArray();
        return new ServedFile(name, HashOf(whole), whole.Length, chunks);
    }

    private sealed class Harness
    {
        public required Guid TenantId { get; init; }
        public required Guid RepoId { get; init; }
        public required Guid ReleaseId { get; init; }
        public required FakeStore Store { get; init; }
        public SpyLifetime Lifetime { get; } = new();
        public SpyAudit Audit { get; } = new();
        public MemoryStream Body { get; } = new();
        public ReleaseDownloadFailures Failures { get; init; } = new(new MemoryCache(new MemoryCacheOptions()));
        public HttpResponse? Response { get; set; }
    }

    private async Task<Harness> SeedAsync(params ServedFile[] files)
    {
        var tenantId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var store = new ChunkStore("test-store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/test" });
        var repo = new Repository { Name = "test-repo", ChunkStore = store, TenantId = tenantId };
        typeof(Repository).GetProperty("Id")!.SetValue(repo, repoId);

        var release = new Release { Id = releaseId, Version = "1.0.0", RepoId = repoId, Repository = repo, CreatedAt = DateTimeOffset.UtcNow };
        var variant = new ReleaseVariant
        {
            ReleaseId = releaseId, Release = release, TargetKey = ReleaseTarget.Default,
            ReleaseDefinitionChecksum = default, CreatedAt = DateTimeOffset.UtcNow, SerializerVersion = 0,
        };

        _db.ChunkStores.Add(store);
        _db.Repositories.Add(repo);
        _db.Releases.Add(release);
        _db.ReleaseVariants.Add(variant);

        var fake = new FakeStore();
        foreach (var file in files)
        {
            fake.Files.Add(file);
            foreach (var chunk in file.Chunks)
            {
                var hash = HashOf(chunk);
                if (fake.Chunks.TryAdd(hash, chunk))
                    _db.Chunks.Add(new Chunk { Checksum = hash, ChunkStoreId = store.Id, Length = chunk.Length, CompressedLength = chunk.Length });
            }
        }

        await _db.SaveChangesAsync(Ct);
        return new Harness { TenantId = tenantId, RepoId = repoId, ReleaseId = releaseId, Store = fake };
    }

    private async Task<IResult> DownloadAsync(Harness harness) => await DownloadAsync(harness, diffReleaseId: null);

    private async Task<IResult> DownloadAsync(Harness harness, Guid? diffReleaseId)
    {
        var method = typeof(ReleaseEndpoints).GetMethod("GetReleaseDownloadAsync", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpRequestLifetimeFeature>(harness.Lifetime);
        httpContext.Response.Body = harness.Body;
        harness.Response = httpContext.Response;

        var quota = new TenantQuotaGuard(
            new BillingLimitsCache(new AllowAllBillingProvider(), new MemoryCache(new MemoryCacheOptions())),
            new TenantUsageService(_db), harness.Audit);

        return await (Task<IResult>)method!.Invoke(null, [
            harness.TenantId, harness.RepoId, harness.ReleaseId, null, null, null, diffReleaseId,
            httpContext.Response, _db, harness.Store, new NoOpMetering(), new BufferedTrafficRecorder(), quota,
            Options.Create(new BillingSettings()), harness.Audit, harness.Failures, NullLoggerFactory.Instance, CancellationToken.None
        ])!;
    }

    [Fact]
    public async Task Intact_release_downloads_as_an_archive_whose_files_all_verify()
    {
        var files = new[] { ValidFile("a.bin", 5000, 3000), ValidFile("b.bin", 100) };
        var harness = await SeedAsync(files);

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Lifetime.Aborted.Should().BeFalse();

        harness.Body.Position = 0;
        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(harness.Body, Ct);
        verified.Select(v => v.Hash).Should().BeEquivalentTo(files.Select(f => f.FileHash));
        harness.Audit.Outcomes.Should().ContainSingle().Which.Should().Be(AuditOutcome.Success);
    }

    /// <summary>
    /// Each file carries its hash as a pax attribute; the legacy <c>.hash</c> sidecar is still
    /// written for older clients, except where the release has a real file of that name.
    /// </summary>
    [Fact]
    public async Task Release_file_named_like_a_sidecar_is_served_once_and_never_shadowed()
    {
        var x = ValidFile("x", 100);
        var realHash = ValidFile("x.hash", 32);
        var y = ValidFile("y", 50);
        var harness = await SeedAsync(x, realHash, y);

        var result = await DownloadAsync(harness);
        result.Should().BeOfType<EmptyHttpResult>();

        var names = new List<string>();
        await using (var decompressor = new ZstdNet.DecompressionStream(new MemoryStream(harness.Body.ToArray())))
        await using (var reader = new System.Formats.Tar.TarReader(decompressor))
        {
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
                names.Add(entry.Name);
        }

        names.Should().Equal("comp/x", "comp/x.hash", "comp/x.hash.hash", "comp/y", "comp/y.hash");

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(harness.Body.ToArray()), Ct);
        verified.Select(v => (v.Name, v.Hash)).Should().Equal(("comp/x", x.FileHash), ("comp/x.hash", realHash.FileHash), ("comp/y", y.FileHash));
    }

    /// <summary>
    /// Two files of the same name in different long directories (over 100 characters in all, so
    /// the ustar header splits them into prefix and name). Every entry has a pax header for its
    /// hash, and System.Formats.Tar ignores the ustar prefix behind one: both used to read back as
    /// "same.txt" and land on top of each other. The pax path now carries the whole name.
    /// </summary>
    [Fact]
    public async Task Same_named_files_in_different_long_directories_keep_their_directories()
    {
        var one = ValidFile("dir_one_long_name_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/nested_level_two_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/same.txt", 100);
        var two = ValidFile("dir_two_long_name_cccccccccccccccccccccccccccccc/nested_level_two_dddddddddddddddddddddddddddddddddddddddddddddddddd/same.txt", 120);
        ("comp/" + one.Name).Length.Should().BeInRange(101, 255);
        var harness = await SeedAsync(one, two);

        (await DownloadAsync(harness)).Should().BeOfType<EmptyHttpResult>();

        var names = new List<string>();
        await using (var decompressor = new ZstdNet.DecompressionStream(new MemoryStream(harness.Body.ToArray())))
        await using (var reader = new System.Formats.Tar.TarReader(decompressor))
        {
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
                names.Add(entry.Name);
        }

        names.Should().Equal($"comp/{one.Name}", $"comp/{one.Name}.hash", $"comp/{two.Name}", $"comp/{two.Name}.hash");

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(harness.Body.ToArray()), Ct);
        verified.Select(v => (v.Name, v.Hash)).Should().Equal(($"comp/{one.Name}", one.FileHash), ($"comp/{two.Name}", two.FileHash));
    }

    [Fact]
    public async Task File_whose_chunks_do_not_add_up_to_it_is_refused_before_anything_is_sent()
    {
        // Each chunk is fine on its own; the definition lists them in the wrong order, so only
        // the file-level hash can tell.
        var file = ValidFile("a.bin", 300, 200);
        var swapped = file with { Chunks = [file.Chunks[1], file.Chunks[0]] };
        var harness = await SeedAsync(swapped);

        var result = await DownloadAsync(harness);

        var problem = result.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(500);
        problem.ProblemDetails.Detail.Should().Contain(file.FileHash.ToHexString());
        harness.Body.Length.Should().Be(0, "nothing may reach the client — not even the archive trailer");
        harness.Lifetime.Aborted.Should().BeFalse("the status code can still report the failure");
    }

    [Fact]
    public async Task Failure_after_streaming_started_aborts_the_response_instead_of_completing_the_archive()
    {
        // The first file is large and incompressible, so the compressor has pushed bytes to the
        // client long before the second, corrupt file is reached.
        var good = ValidFile("a-large.bin", 2_000_000, 2_000_000);
        var corrupt = ValidFile("b-corrupt.bin", 4000, 4000);
        corrupt = corrupt with { Chunks = [corrupt.Chunks[1], corrupt.Chunks[0]] };
        var harness = await SeedAsync(good, corrupt);

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Body.Length.Should().BeGreaterThan(0);
        harness.Lifetime.Aborted.Should().BeTrue("once bytes are out, aborting the connection is the only way to signal failure");

        // What did reach the client must not pass for a complete, valid archive.
        harness.Body.Position = 0;
        var readBack = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(harness.Body.ToArray()), Ct);
        await readBack.Should().ThrowAsync<Exception>();

        harness.Audit.Outcomes.Should().ContainSingle().Which.Should().Be(AuditOutcome.Failed);
    }

    [Fact]
    public async Task Chunk_the_store_rejects_mid_stream_aborts_the_response()
    {
        var good = ValidFile("a-large.bin", 2_000_000, 2_000_000);
        var bad = ValidFile("b.bin", 4000);
        var harness = await SeedAsync(good, bad);
        harness.Store.FailingChunk = HashOf(bad.Chunks[0]);

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Lifetime.Aborted.Should().BeTrue();
    }

    private async Task<IResult> LookUpFailure(Guid tenantId, Guid repoId, Guid releaseId, Guid downloadId, ReleaseDownloadFailures failures)
    {
        var method = typeof(ReleaseEndpoints).GetMethod("GetReleaseDownloadFailure", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return await (Task<IResult>)method!.Invoke(null, [tenantId, repoId, releaseId, downloadId, _db, failures, CancellationToken.None])!;
    }

    private static Guid DownloadIdOf(Harness harness)
    {
        var header = harness.Response!.Headers[ReleaseDownloadFailures.DownloadIdHeader].ToString();
        Guid.TryParse(header, out var id).Should().BeTrue($"every download names itself in {ReleaseDownloadFailures.DownloadIdHeader}");
        return id;
    }

    /// <summary>
    /// After an integrity abort the client can no longer get a status code, so it asks the failure
    /// endpoint with the download id it got in the headers — and gets the same integrity problem a
    /// refusal before streaming carries. Only for that tenant and release.
    /// </summary>
    [Fact]
    public async Task Integrity_abort_mid_stream_can_be_looked_up_by_its_download_id()
    {
        var good = ValidFile("a-large.bin", 2_000_000, 2_000_000);
        var bad = ValidFile("b.bin", 4000);
        var harness = await SeedAsync(good, bad);
        harness.Store.FailingChunk = HashOf(bad.Chunks[0]);

        await DownloadAsync(harness);
        harness.Lifetime.Aborted.Should().BeTrue();
        var downloadId = DownloadIdOf(harness);

        var problem = (await LookUpFailure(harness.TenantId, harness.RepoId, harness.ReleaseId, downloadId, harness.Failures))
            .Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(500);
        problem.ProblemDetails.Extensions[ReleaseIntegrityErrorMiddleware.IntegrityCodeExtension].Should().Be("stored-content-corrupt");
        problem.ProblemDetails.Extensions["objectHash"].Should().Be(HashOf(bad.Chunks[0]).ToHexString());

        (await LookUpFailure(Guid.NewGuid(), harness.RepoId, harness.ReleaseId, downloadId, harness.Failures)).Should().BeOfType<NotFound>("another tenant cannot read it");
        (await LookUpFailure(harness.TenantId, harness.RepoId, Guid.NewGuid(), downloadId, harness.Failures)).Should().BeOfType<NotFound>("nor can it be read through another release");
        (await LookUpFailure(harness.TenantId, harness.RepoId, harness.ReleaseId, Guid.NewGuid(), harness.Failures)).Should().BeOfType<NotFound>();
        (await LookUpFailure(harness.TenantId, Guid.NewGuid(), harness.ReleaseId, downloadId, harness.Failures)).Should().BeOfType<NotFound>("nor through a repository the release is not in");
    }

    [Fact]
    public async Task Download_that_was_not_aborted_by_an_integrity_failure_has_nothing_to_look_up()
    {
        var harness = await SeedAsync(ValidFile("a.bin", 100));

        await DownloadAsync(harness);

        harness.Lifetime.Aborted.Should().BeFalse();
        (await LookUpFailure(harness.TenantId, harness.RepoId, harness.ReleaseId, DownloadIdOf(harness), harness.Failures)).Should().BeOfType<NotFound>();
    }

    [Fact]
    public async Task Chunk_the_store_rejects_before_streaming_is_an_error_status()
    {
        var bad = ValidFile("a.bin", 4000);
        var harness = await SeedAsync(bad);
        harness.Store.FailingChunk = HashOf(bad.Chunks[0]);

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(500);
        harness.Body.Length.Should().Be(0);
    }

    /// <summary>
    /// A chunk whose pack entry fails its checksum (the store's InvalidDataException, not a content
    /// mismatch) is an integrity failure too, and the download remembers it by dropping the chunk's
    /// catalogue row: the next publish of the same content is asked to upload the chunk again, which
    /// repairs the store. A second download is refused the same way instead of failing with an
    /// unrelated error about the missing row.
    /// </summary>
    [Fact]
    public async Task Corrupt_chunk_is_an_integrity_failure_that_drops_its_catalogue_row_so_a_publish_repairs_it()
    {
        var file = ValidFile("a.bin", 4000, 3000);
        var harness = await SeedAsync(file);
        var corrupt = HashOf(file.Chunks[1]);
        harness.Store.CorruptChunk = corrupt;

        var first = await DownloadAsync(harness);

        var problem = first.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(500);
        problem.ProblemDetails.Extensions["objectHash"].Should().Be(corrupt.ToHexString());
        (await _db.Chunks.AnyAsync(c => c.Checksum == corrupt, Ct)).Should().BeFalse("the row is what made a publish skip the chunk");
        (await _db.Chunks.CountAsync(Ct)).Should().Be(1, "only the damaged chunk is forgotten");

        var second = await DownloadAsync(new Harness { TenantId = harness.TenantId, RepoId = harness.RepoId, ReleaseId = harness.ReleaseId, Store = harness.Store });
        second.Should().BeOfType<ProblemHttpResult>().Which.ProblemDetails.Extensions["objectHash"].Should().Be(corrupt.ToHexString());
    }

    /// <summary>
    /// A removed catalogue row is a request to re-upload, not a verdict: if the chunk turns out to
    /// be readable after all (the earlier failure was an incomplete index that has since been
    /// rebuilt), the release still downloads and verifies.
    /// </summary>
    [Fact]
    public async Task Release_whose_chunk_lost_its_row_but_is_intact_still_downloads()
    {
        var file = ValidFile("a.bin", 4000, 3000);
        var harness = await SeedAsync(file);
        _db.Chunks.Remove(await _db.Chunks.FirstAsync(c => c.Checksum == HashOf(file.Chunks[0]), Ct));
        await _db.SaveChangesAsync(Ct);

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Body.Position = 0;
        (await ReleaseArchiveVerifier.VerifyArchiveAsync(harness.Body, Ct)).Select(v => v.Hash).Should().Equal(file.FileHash);
    }

    /// <summary>
    /// A definition converted by BinStash.StoreMigration without its catalogue row carries
    /// FileLength 0. That is "unknown", not a disagreement: the file is still served, and still
    /// verified in full while streaming.
    /// </summary>
    [Fact]
    public async Task Legacy_definition_with_unknown_length_is_served_and_verified()
    {
        var file = ValidFile("a.bin", 300, 200);
        var harness = await SeedAsync(file);
        harness.Store.RecordedLengthOverride = 0;

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Lifetime.Aborted.Should().BeFalse();
        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(harness.Body.ToArray()), Ct);
        verified.Should().ContainSingle().Which.Hash.Should().Be(file.FileHash);
    }

    [Fact]
    public async Task File_definition_length_disagreeing_with_the_release_is_refused_before_streaming()
    {
        var file = ValidFile("a.bin", 100);
        var harness = await SeedAsync(file);
        harness.Store.ReleaseLengthOverride = file.Length + 1;

        var result = await DownloadAsync(harness);

        result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(500);
        harness.Body.Length.Should().Be(0);
    }

    /// <summary>
    /// A diff download (against an older release of the same target) carries a content hash on
    /// every entry, so the CLI's verifier accepts it. Unchanged files used to break it: they
    /// resolved to a zero hash on the base side and the download failed with a 500.
    /// </summary>
    [Fact]
    public async Task Diff_download_entries_all_carry_verifiable_hashes()
    {
        var kept = ValidFile("kept.bin", 4000, 3000);
        var oldChanged = ValidFile("changed.bin", 2000, 1000);
        var newChanged = oldChanged with { Chunks = [oldChanged.Chunks[0], RandomBytes(1500)] };
        newChanged = newChanged with { FileHash = HashOf(newChanged.Chunks.SelectMany(c => c).ToArray()), Length = 3500 };
        var added = ValidFile("added.bin", 700);
        var harness = await SeedAsync(kept, oldChanged, newChanged, added);

        var baseReleaseId = Guid.NewGuid();
        var baseDefinition = HashOf([42]);
        var repo = await _db.Repositories.SingleAsync(Ct);
        var baseRelease = new Release { Id = baseReleaseId, Version = "0.9.0", RepoId = repo.Id, Repository = repo, CreatedAt = DateTimeOffset.UtcNow };
        _db.Releases.Add(baseRelease);
        _db.ReleaseVariants.Add(new ReleaseVariant
        {
            ReleaseId = baseReleaseId, Release = baseRelease, TargetKey = ReleaseTarget.Default,
            ReleaseDefinitionChecksum = baseDefinition, CreatedAt = DateTimeOffset.UtcNow, SerializerVersion = 0,
        });
        await _db.SaveChangesAsync(Ct);

        harness.Store.FilesByDefinition[default(Hash32).ToHexString()] = [kept, newChanged with { Name = "changed.bin" }, added];
        harness.Store.FilesByDefinition[baseDefinition.ToHexString()] = [kept, oldChanged];

        var result = await DownloadAsync(harness, baseReleaseId);

        result.Should().BeOfType<EmptyHttpResult>();
        harness.Lifetime.Aborted.Should().BeFalse();

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(harness.Body.ToArray()), Ct);
        verified.Select(v => v.Name).Should().BeEquivalentTo(
            "delta-manifest.json",
            $"chunks/{HashOf(newChanged.Chunks[1]).ToHexString()}",
            $"files/{added.FileHash.ToHexString()}");
        verified.Single(v => v.Name.StartsWith("files/", StringComparison.Ordinal)).Hash.Should().Be(added.FileHash);
    }

    /// <summary>
    /// The release row exists and names a definition the store no longer has: a server-side data
    /// loss, raised for ReleaseIntegrityErrorMiddleware to answer — not a bare 500, not a 404.
    /// </summary>
    [Fact]
    public async Task Missing_release_definition_is_an_integrity_error_naming_the_release()
    {
        var harness = await SeedAsync(ValidFile("a.bin", 100));
        harness.Store.ReleaseDefinitionMissing = true;

        var act = () => DownloadAsync(harness);

        var ex = (await act.Should().ThrowAsync<ReleasePackageIntegrityException>()).Which;
        ex.IsMissing.Should().BeTrue();
        ex.ReleaseId.Should().Be(harness.ReleaseId.ToString());
        ex.ExpectedHash.Should().Be(default(Hash32).ToHexString());
        harness.Body.Length.Should().Be(0);
    }

    [Theory]
    [InlineData(true, "Release definition is missing", ReleaseIntegrityErrorMiddleware.MissingCode)]
    [InlineData(false, "Release definition is corrupt", ReleaseIntegrityErrorMiddleware.CorruptCode)]
    public async Task Middleware_answers_a_lost_or_corrupt_definition_with_a_logged_problem(bool missing, string title, string code)
    {
        var releaseId = Guid.NewGuid().ToString();
        var hash = new string('a', 64);
        var ex = missing
            ? ReleasePackageIntegrityException.Missing(hash, releaseId)
            : new ReleasePackageIntegrityException(hash, new string('b', 64), "x.rdef");

        var logger = new CapturingLogger();
        var middleware = new ReleaseIntegrityErrorMiddleware(_ => throw ex, logger);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.RouteValues["id"] = missing ? "not-used-when-the-exception-names-it" : releaseId;

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(500);
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Response.Body.Position = 0;
        using var json = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body, cancellationToken: Ct);
        json.RootElement.GetProperty("title").GetString().Should().Be(title);
        json.RootElement.GetProperty("detail").GetString().Should().Contain(releaseId).And.Contain(hash);
        json.RootElement.GetProperty(ReleaseIntegrityErrorMiddleware.IntegrityCodeExtension).GetString().Should().Be(code);
        json.RootElement.GetProperty("releaseId").GetString().Should().Be(releaseId);
        logger.ErrorCount.Should().Be(1);
    }

    private sealed class CapturingLogger : ILogger<ReleaseIntegrityErrorMiddleware>
    {
        public int ErrorCount { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                ErrorCount++;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Fakes

    private sealed class FakeStore : IChunkStoreService
    {
        public Dictionary<Hash32, byte[]> Chunks { get; } = new();
        public List<ServedFile> Files { get; } = [];

        /// <summary>A chunk whose read fails the way ObjectStore reports misdirected content.</summary>
        public Hash32? FailingChunk { get; set; }

        /// <summary>A chunk whose pack entry fails its checksum, as ObjectStore reports rot.</summary>
        public Hash32? CorruptChunk { get; set; }

        /// <summary>Makes the release definition declare a different length than the file definition.</summary>
        public long? ReleaseLengthOverride { get; set; }

        /// <summary>Makes the stored file definition record a different length.</summary>
        public long? RecordedLengthOverride { get; set; }

        public Task<byte[]?> RetrieveChunkAsync(ChunkStore store, string chunkId)
        {
            var hash = Hash32.FromHexString(chunkId);
            if (hash == FailingChunk)
                throw new ContentIntegrityException(ContentObjectKind.Chunk, hash, HashOf([0]), $"Chunk {chunkId} failed content verification.");
            if (hash == CorruptChunk)
                throw new InvalidDataException("Checksum mismatch – data corrupted");

            return Task.FromResult(Chunks.TryGetValue(hash, out var data) ? data : null);
        }

        public Task<byte[]?> RetrieveFileDefinitionAsync(ChunkStore store, string fileHash)
        {
            var file = Files.Single(f => f.FileHash.ToHexString() == fileHash);
            var record = new FileDefinitionRecord
            {
                FileHash = file.FileHash,
                FileLength = RecordedLengthOverride ?? file.Length,
                ChunkHashes = file.Chunks.Select(HashOf).ToList(),
            };
            return Task.FromResult<byte[]?>(record.Serialize());
        }

        /// <summary>Per release definition hash, the files it lists; otherwise every file in <see cref="Files"/>.</summary>
        public Dictionary<string, List<ServedFile>> FilesByDefinition { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Makes the release definition read fail the way ObjectStore reports a missing file.</summary>
        public bool ReleaseDefinitionMissing { get; set; }

        public Task<byte[]?> RetrieveReleasePackageAsync(ChunkStore store, string packageId)
        {
            if (ReleaseDefinitionMissing)
                throw new FileNotFoundException(packageId + ".rdef");

            var files = FilesByDefinition.TryGetValue(packageId, out var listed) ? listed : Files;
            var package = new ReleasePackage
            {
                OutputArtifacts = files.Select(f => new OutputArtifact
                {
                    Path = $"comp/{f.Name}",
                    ComponentName = "comp",
                    Kind = OutputArtifactKind.File,
                    RequiresBytePerfectReconstruction = false,
                    Backing = new OpaqueBlobBacking { ContentHash = f.FileHash, Length = ReleaseLengthOverride ?? f.Length },
                }).ToList(),
            };
            return Task.FromResult<byte[]?>(ReleasePackageSerializer.SerializeAsync(package).GetAwaiter().GetResult().Data);
        }

        public Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(ChunkStore store, string chunkId, ReadOnlyMemory<byte> chunkData) => throw new NotSupportedException();
        public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ChunkStore store, ReadOnlyMemory<byte> data) => throw new NotSupportedException();
        public Task<bool> StoreReleasePackageAsync(ChunkStore store, ReadOnlyMemory<byte> packageData) => throw new NotSupportedException();
        public Task<bool> DeleteReleasePackageAsync(ChunkStore store, string packageId) => throw new NotSupportedException();
        public Task<bool> RebuildStorageAsync(ChunkStore store) => Task.FromResult(true);
        public Task<bool> RebuildStorageWithProgressAsync(ChunkStore store, IProgress<bool> progress, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(ChunkStore store, IReadOnlyCollection<string> fileHashes) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(ChunkStore store, IReadOnlyCollection<string> packageIds) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync(ChunkStore store) => Task.FromResult(new ChunkStorePhysicalStats());
    }

    private sealed class SpyLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed class SpyAudit : IAuditLogWriter
    {
        public List<AuditOutcome> Outcomes { get; } = [];

        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default)
        {
            if (entry.Action == AuditActions.ReleaseDownloaded)
                Outcomes.Add(entry.Outcome);
            return Task.CompletedTask;
        }
    }

    private sealed class NoOpMetering : IUsageMeteringService
    {
        public void RecordIngest(Guid tenantId, long bytes) { }
        public void RecordEgress(Guid tenantId, long bytes) { }
        public Task RecordStorageSnapshotAsync(Guid tenantId, long bytes, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AllowAllBillingProvider : IBillingProvider
    {
        public Task<IBillingLimits> GetLimitsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<IBillingLimits>(new Limits());

        private sealed class Limits : IBillingLimits
        {
            public bool IsStorageAllowed => true;
            public bool IsIngestAllowed => true;
            public bool IsEgressAllowed => true;
            public long MaxStorageBytes => long.MaxValue;
        }
    }
}
