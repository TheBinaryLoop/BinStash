// Copyright (C) 2025-2026  Lukas Eßmann
//
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
//
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
//
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Reflection;
using System.Security.Claims;
using BinStash.Contracts.ChunkStore;
using BinStash.Contracts.Ingest;
using BinStash.Contracts.Release;
using BinStash.Core.Auditing;
using BinStash.Core.Auth;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Auth.Repository;
using BinStash.Core.Auth.Tenant;
using BinStash.Core.Billing;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Ingestion;
using BinStash.Core.Traffic;
using BinStash.Grpc;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Instance;
using BinStash.Server.Auth.Repository;
using BinStash.Server.Auth.Tenant;
using BinStash.Server.Billing;
using BinStash.Server.Configuration;
using BinStash.Server.Context;
using BinStash.Server.Endpoints;
using BinStash.Server.GraphQL;
using BinStash.Server.GraphQL.Features.Repositories;
using BinStash.Server.GraphQL.Features.Tenants;
using BinStash.Server.Grpc;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Usage;
using BinStash.Server.Tests.Ingest;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using BinStash.Server.Services.Releases;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Auth;

/// <summary>
/// Cross-repository and cross-tenant access is refused on every path that takes an object id
/// (G1 in the ISO 27001 assessment and the audit that followed it). Authorization runs through the
/// real permission handlers over the test database, so "refused" is proven against the rules
/// production evaluates rather than against a stub.
/// </summary>
/// <remarks>
/// The world: two tenants T1 and T2 on one shared chunk store. T1 holds repositories A1 and A2,
/// T2 holds B. Each repository has one release and one open ingest session. The callers are an
/// instance admin, a tenant admin of T1, a member of T1 with Reader on A1 only, and a T1 service
/// account whose key carries tenant:admin.
/// </remarks>
public sealed class CrossTenantAccessTests : IAsyncDisposable
{
    /// <summary>
    /// Same fixed id as UserAdminMutationServiceTests: <see cref="InstancePermissionHandler"/>
    /// caches the InstanceAdmin role id in a static field for the life of the test process.
    /// </summary>
    private static readonly Guid InstanceAdminRoleId = Guid.Parse("0195c0de-0000-7000-8000-00000000a0a0");

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _scope;

    private BinStashDbContext Db => _scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
    private IAuthorizationService Auth => _scope.ServiceProvider.GetRequiredService<IAuthorizationService>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Guid _t1 = Guid.NewGuid();
    private readonly Guid _t2 = Guid.NewGuid();

    private readonly Guid _repoA1 = Guid.NewGuid();
    private readonly Guid _repoA2 = Guid.NewGuid();
    private readonly Guid _repoB = Guid.NewGuid();

    private readonly Guid _releaseA1 = Guid.NewGuid();
    private readonly Guid _releaseA2 = Guid.NewGuid();
    private readonly Guid _releaseB = Guid.NewGuid();

    private readonly Guid _sessionA1 = Guid.NewGuid();
    private readonly Guid _sessionB = Guid.NewGuid();

    private readonly Guid _instanceAdmin = Guid.NewGuid();
    private readonly Guid _tenantAdminT1 = Guid.NewGuid();
    private readonly Guid _readerA1 = Guid.NewGuid();
    private readonly Guid _serviceAccountT1 = Guid.NewGuid();

    private ChunkStore _sharedStore = null!;
    private ChunkStore _otherStore = null!;

    public CrossTenantAccessTests()
    {
        var services = new ServiceCollection();
        AddAuthorizationServices(services, _dbName);

        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
    }

    private static void AddAuthorizationServices(IServiceCollection services, string dbName)
    {
        services.AddLogging();
        services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(dbName));

        // Same policy names and handlers as Program.cs.
        services.AddAuthorizationCore(options =>
        {
            options.AddPolicy("Permission:Instance:Admin", p => p.AddRequirements(new InstancePermissionRequirement(InstancePermission.Admin)));
            options.AddPolicy("Permission:Tenant:Admin", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Admin)));
            options.AddPolicy("Permission:Tenant:Member", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Member)));
            options.AddPolicy("Permission:Repo:Admin", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Admin)));
            options.AddPolicy("Permission:Repo:Write", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Write)));
            options.AddPolicy("Permission:Repo:Read", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Read)));
        });
        services.AddScoped<IAuthorizationHandler, InstancePermissionHandler>();
        services.AddScoped<IAuthorizationHandler, TenantPermissionHandler>();
        services.AddScoped<IAuthorizationHandler, RepositoryPermissionHandler>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _root.DisposeAsync();
    }

    // -------------------------------------------------------------------------
    // Seeding
    // -------------------------------------------------------------------------

    private async Task SeedAsync()
    {
        Db.Roles.Add(new IdentityRole<Guid> { Id = InstanceAdminRoleId, Name = "InstanceAdmin", NormalizedName = "INSTANCEADMIN" });
        Db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _instanceAdmin, RoleId = InstanceAdminRoleId });

        Db.Tenants.AddRange(
            new Tenant { Id = _t1, Name = "One", Slug = "one", Status = TenantStatus.Active },
            new Tenant { Id = _t2, Name = "Two", Slug = "two", Status = TenantStatus.Active });

        _sharedStore = new ChunkStore("shared", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/shared" });
        _otherStore = new ChunkStore("other", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/other" });
        Db.ChunkStores.AddRange(_sharedStore, _otherStore);

        foreach (var (repoId, tenantId, name, releaseId) in new[]
                 {
                     (_repoA1, _t1, "a1", _releaseA1),
                     (_repoA2, _t1, "a2", _releaseA2),
                     (_repoB, _t2, "b", _releaseB)
                 })
        {
            var repo = new Repository { Name = name, ChunkStore = _sharedStore, ChunkStoreId = _sharedStore.Id, TenantId = tenantId, StorageClass = "standard", CreatedAt = DateTimeOffset.UtcNow };
            typeof(Repository).GetProperty("Id")!.SetValue(repo, repoId);
            Db.Repositories.Add(repo);

            var release = new Release { Id = releaseId, Version = "1.0.0", RepoId = repoId, Repository = repo, CreatedAt = DateTimeOffset.UtcNow };
            Db.Releases.Add(release);
            Db.ReleaseVariants.Add(new ReleaseVariant
            {
                ReleaseId = releaseId, Release = release, TargetKey = ReleaseTarget.Default,
                ReleaseDefinitionChecksum = default, CreatedAt = DateTimeOffset.UtcNow, SerializerVersion = 0,
            });
        }

        foreach (var (sessionId, repoId) in new[] { (_sessionA1, _repoA1), (_sessionB, _repoB) })
        {
            Db.IngestSessions.Add(new IngestSession
            {
                Id = sessionId,
                RepoId = repoId,
                State = IngestSessionState.InProgress,
                StartedAt = DateTimeOffset.UtcNow,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
            });
        }

        AddMember(_t1, _tenantAdminT1, TenantRoles.Admin);
        AddMember(_t1, _readerA1, role: null);

        Db.RepositoryRoleAssignments.Add(new RepositoryRoleAssignment
        {
            RepositoryId = _repoA1, SubjectType = SubjectType.User, SubjectId = _readerA1,
            RoleName = RepositoryRoles.Reader, GrantedAt = DateTimeOffset.UtcNow
        });

        // A grant inside T2, so a cross-tenant revoke has something to remove.
        Db.RepositoryRoleAssignments.Add(new RepositoryRoleAssignment
        {
            RepositoryId = _repoB, SubjectType = SubjectType.User, SubjectId = Guid.NewGuid(),
            RoleName = RepositoryRoles.Owner, GrantedAt = DateTimeOffset.UtcNow
        });

        Db.ServiceAccounts.Add(new ServiceAccount { Id = _serviceAccountT1, Name = "ci", TenantId = _t1, CreatedAt = DateTimeOffset.UtcNow });

        await Db.SaveChangesAsync(Ct);
    }

    private void AddMember(Guid tenantId, Guid userId, string? role)
    {
        Db.TenantMembers.Add(new TenantMember { TenantId = tenantId, UserId = userId, JoinedAt = DateTimeOffset.UtcNow });
        if (role is not null)
            Db.TenantRoleAssignments.Add(new TenantRoleAssignment { TenantId = tenantId, UserId = userId, RoleName = role, GrantedAt = DateTimeOffset.UtcNow });
    }

    private static ClaimsPrincipal User(Guid userId)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"));

    private static ClaimsPrincipal Machine(Guid serviceAccountId, params string[] scopes)
        => new(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, serviceAccountId.ToString()), new Claim("auth_type", "machine") }
                .Concat(scopes.Select(s => new Claim("scope", s))),
            "ApiKey"));

    private async Task<bool> CanAsync(ClaimsPrincipal user, Guid tenantId, Guid repoId, RepositoryPermission permission = RepositoryPermission.Read)
        => (await Auth.AuthorizeAsync(user, new RepositoryAuthResource(tenantId, repoId), $"Permission:Repo:{permission}")).Succeeded;

    private static int StatusOf(IResult result)
        => result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode ?? 200;

    // -------------------------------------------------------------------------
    // RepositoryPermissionHandler: the repository must belong to the tenant on every path
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Tenant_admin_is_refused_a_repository_of_another_tenant_named_under_their_own()
    {
        await SeedAsync();

        (await CanAsync(User(_tenantAdminT1), _t1, _repoB, RepositoryPermission.Admin)).Should().BeFalse(
            "the route says T1, but repository B is T2's; being admin of T1 says nothing about it");
        (await CanAsync(User(_tenantAdminT1), _t2, _repoB)).Should().BeFalse("not a member of T2");
    }

    [Fact]
    public async Task Tenant_admin_keeps_access_to_their_own_tenants_repositories()
    {
        await SeedAsync();

        (await CanAsync(User(_tenantAdminT1), _t1, _repoA1, RepositoryPermission.Admin)).Should().BeTrue();
        (await CanAsync(User(_tenantAdminT1), _t1, _repoA2, RepositoryPermission.Admin)).Should().BeTrue();
    }

    [Fact]
    public async Task Instance_admin_crosses_tenants_only_with_the_tenant_the_repository_belongs_to()
    {
        await SeedAsync();

        (await CanAsync(User(_instanceAdmin), _t2, _repoB, RepositoryPermission.Admin)).Should().BeTrue(
            "an instance admin may act in any tenant");
        (await CanAsync(User(_instanceAdmin), _t1, _repoB)).Should().BeFalse(
            "but a repository is only ever reached through the tenant that owns it");
        (await CanAsync(User(_instanceAdmin), _t1, Guid.NewGuid())).Should().BeFalse(
            "and a repository that does not exist is not authorized for anyone");
    }

    [Fact]
    public async Task Repository_grant_covers_that_repository_in_its_own_tenant_only()
    {
        await SeedAsync();

        (await CanAsync(User(_readerA1), _t1, _repoA1)).Should().BeTrue();
        (await CanAsync(User(_readerA1), _t1, _repoA1, RepositoryPermission.Write)).Should().BeFalse("Reader does not write");
        (await CanAsync(User(_readerA1), _t1, _repoA2)).Should().BeFalse("no grant on A2");
        (await CanAsync(User(_readerA1), _t1, _repoB)).Should().BeFalse("B is another tenant's");
        (await CanAsync(User(_readerA1), _t2, _repoA1)).Should().BeFalse("A1 is not T2's");
    }

    [Fact]
    public async Task Service_account_key_is_confined_to_its_own_tenants_repositories()
    {
        await SeedAsync();
        var key = Machine(_serviceAccountT1, TenantScopes.Admin);

        (await CanAsync(key, _t1, _repoA1, RepositoryPermission.Write)).Should().BeTrue();
        (await CanAsync(key, _t1, _repoB, RepositoryPermission.Write)).Should().BeFalse();
        (await CanAsync(key, _t2, _repoB, RepositoryPermission.Write)).Should().BeFalse();
    }

    // -------------------------------------------------------------------------
    // REST release download (G1)
    // -------------------------------------------------------------------------

    private async Task<IResult> DownloadAsync(Guid tenantId, Guid repoId, Guid releaseId, Guid? diffReleaseId = null)
    {
        var method = typeof(ReleaseEndpoints).GetMethod("GetReleaseDownloadAsync", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var httpContext = new DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();

        var quota = new TenantQuotaGuard(
            new BillingLimitsCache(new AllowAllBillingProvider(), new MemoryCache(new MemoryCacheOptions())),
            new TenantUsageService(Db), new NullAudit());

        return await (Task<IResult>)method!.Invoke(null, [
            tenantId, repoId, releaseId, null, null, null, diffReleaseId,
            httpContext.Response, Db, new IngestContentValidationTests.InMemoryChunkStoreService(),
            new IngestContentValidationTests.NoOpMetering(), new BufferedTrafficRecorder(), quota,
            Options.Create(new BillingSettings()), new NullAudit(), new ReleaseDownloadFailures(new MemoryCache(new MemoryCacheOptions())), NullLoggerFactory.Instance, CancellationToken.None
        ])!;
    }

    [Fact]
    public async Task Download_of_a_release_from_another_tenants_repository_is_not_found()
    {
        await SeedAsync();

        // Authorized for A1 (the route), asking for B's release by id.
        StatusOf(await DownloadAsync(_t1, _repoA1, _releaseB)).Should().Be(404);
    }

    [Fact]
    public async Task Download_of_a_release_from_a_sibling_repository_is_not_found()
    {
        await SeedAsync();

        StatusOf(await DownloadAsync(_t1, _repoA1, _releaseA2)).Should().Be(404);
    }

    [Fact]
    public async Task Download_diffed_against_a_release_of_another_repository_is_not_found()
    {
        await SeedAsync();

        StatusOf(await DownloadAsync(_t1, _repoA1, _releaseA1, diffReleaseId: _releaseB)).Should().Be(404);
        StatusOf(await DownloadAsync(_t1, _repoA1, _releaseA1, diffReleaseId: _releaseA2)).Should().Be(404);
    }

    [Fact]
    public async Task Download_through_a_tenant_that_does_not_own_the_repository_is_not_found()
    {
        await SeedAsync();

        StatusOf(await DownloadAsync(_t2, _repoA1, _releaseA1)).Should().Be(404);
    }

    // -------------------------------------------------------------------------
    // REST ingest
    // -------------------------------------------------------------------------

    private static Task<IResult> InvokeIngest(string name, params object?[] args)
    {
        var method = typeof(IngestSessionEndpoints).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return (Task<IResult>)method!.Invoke(null, args)!;
    }

    [Fact]
    public async Task Ingest_session_cannot_be_opened_on_another_tenants_repository()
    {
        await SeedAsync();
        var quota = new TenantQuotaGuard(
            new BillingLimitsCache(new AllowAllBillingProvider(), new MemoryCache(new MemoryCacheOptions())),
            new TenantUsageService(Db), new NullAudit());
        var before = await Db.IngestSessions.CountAsync(Ct);

        var result = await InvokeIngest("CreateIngestSessionAsync",
            _t1, _repoB, new CreateIngestSessionRequest("test", "9.9.9"), Db, quota, CancellationToken.None);

        StatusOf(result).Should().Be(404);
        (await Db.IngestSessions.CountAsync(Ct)).Should().Be(before);
    }

    [Fact]
    public async Task Chunk_batch_naming_another_repositorys_session_in_its_header_is_refused()
    {
        await SeedAsync();
        var data = new byte[100];
        Random.Shared.NextBytes(data);
        var chunks = new List<ChunkUploadDto>
        {
            new() { Checksum = new BinStash.Contracts.Hashing.Hash32(Blake3.Hasher.Hash(data).AsSpan()).ToHexString(), Data = data }
        };

        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ingest-Session-Id"] = _sessionB.ToString();

        // The route (validated by the filter) is A1's session; the header names B's.
        var result = await InvokeIngest("UploadChunksBatchAsync", _repoA1, _sessionA1, chunks, Db,
            new IngestContentValidationTests.InMemoryChunkStoreService(),
            new GcQuarantineService(Db, NullLogger<GcQuarantineService>.Instance), new BufferedTrafficRecorder(), context.Request);

        StatusOf(result).Should().Be(400);
        var foreign = await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct);
        foreign.ChunksSeenTotal.Should().Be(0, "another repository's session must not be touched");
        (await Db.Chunks.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task File_definition_batch_naming_another_repositorys_session_in_its_header_is_refused()
    {
        await SeedAsync();
        var expiresBefore = (await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct)).ExpiresAt;
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Ingest-Session-Id"] = _sessionB.ToString();
        // A well-formed (empty) batch, so nothing but the session binding can refuse it.
        context.Request.Body = new MemoryStream(await FileDefinitionBatchCodec.EncodeAsync(
            Array.Empty<KeyValuePair<BinStash.Contracts.Hashing.Hash32, (List<BinStash.Contracts.Hashing.Hash32> Chunks, long Length)>>(), Ct));

        var result = await InvokeIngest("UploadFileDefinitionsBatchAsync", _repoA1, _sessionA1, Db,
            new IngestContentValidationTests.InMemoryChunkStoreService(),
            new GcQuarantineService(Db, NullLogger<GcQuarantineService>.Instance), NullLoggerFactory.Instance, context.Request);

        StatusOf(result).Should().Be(400);
        var foreign = await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct);
        foreign.FilesSeenTotal.Should().Be(0);
        foreign.ExpiresAt.Should().Be(expiresBefore, "another repository's session must not be kept alive");
    }

    [Fact]
    public async Task Missing_chunk_analysis_of_another_tenants_repository_is_not_found()
    {
        await SeedAsync();
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(ChecksumCompressor.TransposeCompress([]));

        var method = typeof(RepositoryAnalysisEndpoints).GetMethod("GetMissingChunksAsync", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        var result = await (Task<IResult>)method!.Invoke(null, [_t1, _repoB, context.Request, Db, CancellationToken.None])!;

        StatusOf(result).Should().Be(404);
    }

    // -------------------------------------------------------------------------
    // gRPC ingest
    // -------------------------------------------------------------------------

    private IngestGrpcService NewGrpcService() => new(
        Db, new IngestContentValidationTests.InMemoryChunkStoreService(),
        new IngestContentValidationTests.AllowAllAuthorizationService(),
        new IngestContentValidationTests.NoOpMetering(), new BufferedTrafficRecorder(),
        new GcQuarantineService(Db, NullLogger<GcQuarantineService>.Instance), NullLogger<IngestGrpcService>.Instance);

    [Fact]
    public async Task Grpc_chunk_upload_into_another_repositorys_session_is_refused()
    {
        await SeedAsync();
        var data = new byte[64];
        Random.Shared.NextBytes(data);
        var request = new UploadChunkRequest
        {
            Checksum = ByteString.CopyFrom(Blake3.Hasher.Hash(data).AsSpan()),
            Data = ByteString.CopyFrom(data)
        };

        // Write on A1 is granted (allow-all); the session named is B's.
        var act = () => NewGrpcService().UploadChunks(
            new IngestContentValidationTests.ListStreamReader<UploadChunkRequest>([request]),
            new IngestContentValidationTests.FakeServerCallContext(_sessionB, _repoA1));

        await act.Should().ThrowAsync<RpcException>();
        var foreign = await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct);
        foreign.ChunksSeenTotal.Should().Be(0);
        (await Db.Chunks.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Grpc_file_definition_upload_into_another_repositorys_session_is_refused()
    {
        await SeedAsync();
        var expiresBefore = (await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct)).ExpiresAt;

        var act = () => NewGrpcService().UploadFileDefinitions(
            new IngestContentValidationTests.ListStreamReader<UploadFileDefinitionsRequest>([]),
            new IngestContentValidationTests.FakeServerCallContext(_sessionB, _repoA1));

        await act.Should().ThrowAsync<RpcException>();
        var foreign = await Db.IngestSessions.AsNoTracking().SingleAsync(s => s.Id == _sessionB, Ct);
        foreign.ExpiresAt.Should().Be(expiresBefore, "another repository's session must not be kept alive");
        foreign.FilesSeenTotal.Should().Be(0);
    }

    // -------------------------------------------------------------------------
    // GraphQL
    // -------------------------------------------------------------------------

    private IHttpContextAccessor AccessorFor(ClaimsPrincipal user, Guid tenantId)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext>(new TenantContext { TenantId = tenantId, TenantSlug = "t", IsResolved = true });
        return new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), User = user }
        };
    }

    [Fact]
    public async Task Tenant_query_does_not_return_a_tenant_the_caller_is_not_a_member_of()
    {
        await SeedAsync();
        var sut = new TenantQueryService(Db, AccessorFor(User(_tenantAdminT1), _t1), Auth);

        var act = () => sut.GetTenantByIdAsync(_t2, Ct);

        await act.Should().ThrowAsync<GraphQLException>().WithMessage("Forbidden.");
        (await sut.GetTenantByIdAsync(_t1, Ct))!.Id.Should().Be(_t1);
    }

    [Fact]
    public async Task Tenant_query_still_serves_any_tenant_to_an_instance_admin()
    {
        await SeedAsync();
        var sut = new TenantQueryService(Db, AccessorFor(User(_instanceAdmin), _t1), Auth);

        (await sut.GetTenantByIdAsync(_t2, Ct))!.Id.Should().Be(_t2);
    }

    [Fact]
    public async Task Repository_access_of_another_tenants_repository_cannot_be_granted_or_revoked()
    {
        await SeedAsync();
        var sut = new RepositoryMutationService(Db, AccessorFor(User(_tenantAdminT1), _t1), Auth, new NullAudit());
        var grantsOnB = await Db.RepositoryRoleAssignments.CountAsync(a => a.RepositoryId == _repoB, Ct);
        var victim = await Db.RepositoryRoleAssignments.AsNoTracking().FirstAsync(a => a.RepositoryId == _repoB, Ct);

        var grant = () => sut.GrantRepositoryAccessAsync(_repoB, (short)SubjectType.User, _tenantAdminT1, RepositoryRoles.Owner, Ct);
        var revoke = () => sut.RevokeRepositoryAccessAsync(_repoB, (short)victim.SubjectType, victim.SubjectId, Ct);

        await grant.Should().ThrowAsync<GraphQLException>();
        await revoke.Should().ThrowAsync<GraphQLException>();
        (await Db.RepositoryRoleAssignments.CountAsync(a => a.RepositoryId == _repoB, Ct)).Should().Be(grantsOnB);
    }

    [Fact]
    public async Task New_repository_takes_its_chunk_store_from_its_own_tenants_storage_class()
    {
        await SeedAsync();

        // Same class name in both tenants, backed by different stores. The foreign mapping is
        // inserted first, so a lookup by name alone would find it.
        Db.StorageClassMappings.Add(new StorageClassMapping { TenantId = _t2, StorageClassName = "standard", ChunkStoreId = _otherStore.Id, IsDefault = true, IsEnabled = true });
        await Db.SaveChangesAsync(Ct);
        Db.StorageClassMappings.Add(new StorageClassMapping { TenantId = _t1, StorageClassName = "standard", ChunkStoreId = _sharedStore.Id, IsDefault = true, IsEnabled = true });
        await Db.SaveChangesAsync(Ct);

        var sut = new RepositoryMutationService(Db, AccessorFor(User(_tenantAdminT1), _t1), Auth, new NullAudit());
        var created = await sut.CreateRepositoryAsync(new CreateRepositoryInput { Name = "new", StorageClassName = "standard" }, Ct);

        var repo = await Db.Repositories.AsNoTracking().SingleAsync(r => r.Id == created.Id, Ct);
        repo.ChunkStoreId.Should().Be(_sharedStore.Id);
        repo.TenantId.Should().Be(_t1);
    }

    [Fact]
    public async Task Background_job_progress_subscription_is_for_instance_admins_only()
    {
        await SeedAsync();
        var receiver = new ServiceCollection()
            .AddGraphQLServer().AddInMemorySubscriptions().Services
            .BuildServiceProvider()
            .GetRequiredService<ITopicEventReceiver>();
        var sut = new Subscription();

        var asTenantAdmin = async () => await sut.SubscribeToBackgroundJobProgressAsync(Guid.NewGuid(), User(_tenantAdminT1), Auth, receiver, Ct);
        var asMachine = async () => await sut.SubscribeToBackgroundJobProgressAsync(Guid.NewGuid(), Machine(_serviceAccountT1, TenantScopes.Admin), Auth, receiver, Ct);

        await asTenantAdmin.Should().ThrowAsync<GraphQLException>().WithMessage("Forbidden.");
        await asMachine.Should().ThrowAsync<GraphQLException>().WithMessage("Forbidden.");

        var stream = await sut.SubscribeToBackgroundJobProgressAsync(Guid.NewGuid(), User(_instanceAdmin), Auth, receiver, Ct);
        stream.Should().NotBeNull();
        await stream.DisposeAsync();
    }

    /// <summary>
    /// The same rule, end to end through HotChocolate: the subscriber's principal has to reach the
    /// subscribe resolver (it is injected, not a schema argument), or admins would be refused too.
    /// </summary>
    [Fact]
    public async Task Background_job_progress_subscription_through_the_executor_admits_only_instance_admins()
    {
        await SeedAsync();

        var services = new ServiceCollection();
        AddAuthorizationServices(services, _dbName);
        services
            .AddGraphQLServer()
            .AddAuthorization()
            .AddQueryType(d => d.Name("Query").Field("ping").Type<HotChocolate.Types.StringType>().Resolve(_ => new ValueTask<object?>("pong")))
            .AddSubscriptionType<SubscriptionType>()
            .AddInMemorySubscriptions();

        await using var provider = services.BuildServiceProvider();
        var executor = await provider.GetRequestExecutorAsync(cancellationToken: Ct);

        async Task<IExecutionResult> SubscribeAsAsync(ClaimsPrincipal user)
            => await executor.ExecuteAsync(
                OperationRequestBuilder.New()
                    .SetDocument($"subscription {{ backgroundJobProgress(jobId: \"{Guid.NewGuid()}\") {{ jobId }} }}")
                    .SetUser(user)
                    .Build(),
                Ct);

        var refused = await SubscribeAsAsync(User(_tenantAdminT1));
        refused.ExpectOperationResult().Errors.Should().ContainSingle().Which.Message.Should().Be("Forbidden.");

        var admitted = await SubscribeAsAsync(User(_instanceAdmin));
        admitted.IsStreamResult().Should().BeTrue("an instance admin gets the event stream");
        await admitted.DisposeAsync();
    }

    // -------------------------------------------------------------------------
    // Stubs
    // -------------------------------------------------------------------------

    private sealed class NullAudit : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default) => Task.CompletedTask;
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
