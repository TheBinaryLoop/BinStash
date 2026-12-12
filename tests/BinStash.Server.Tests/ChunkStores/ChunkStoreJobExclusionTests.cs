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

using System.Security.Claims;
using System.Text.Json;
using BinStash.Core.Auditing;
using BinStash.Core.Entities;
using BinStash.Core.Storage.Gc;
using BinStash.Infrastructure.Data;
using BinStash.Server.Configuration;
using BinStash.Server.GraphQL;
using BinStash.Server.GraphQL.Features.ChunkStores;
using BinStash.Server.HostedServices;
using BinStash.Server.Services.ChunkStores;
using FluentAssertions;
using HotChocolate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>
/// Garbage collection, rebuild, verify and release upgrade exclude each other per chunk store,
/// whichever path queues them: the four GraphQL mutations and the GC scheduler all go through
/// <see cref="ChunkStoreJobGate"/>. Before, a GC or rebuild could start while a verify ran, and
/// a rebuild or upgrade did not look at any other job type at all.
/// </summary>
public sealed class ChunkStoreJobExclusionTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly BinStashDbContext _db;
    private readonly ChunkStoreJobGate _gate = new();
    private readonly RebuildJobChannel _rebuildChannel = new();
    private readonly GcJobChannel _gcChannel = new();
    private readonly VerifyJobChannel _verifyChannel = new();
    private readonly System.Threading.Channels.Channel<Guid> _upgradeChannel = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    private readonly ChunkStore _store;

    public ChunkStoreJobExclusionTests()
    {
        _db = NewDb();
        _store = new ChunkStore("store-a", Core.Entities.ChunkStoreType.Local, new LocalFolderBackendSettings { Path = System.IO.Path.GetTempPath() });
        _db.ChunkStores.Add(_store);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private BinStashDbContext NewDb(bool slowSave = false)
    {
        var options = new DbContextOptionsBuilder<BinStashDbContext>().UseInMemoryDatabase(_dbName);
        if (slowSave)
            options.AddInterceptors(new SlowSaveInterceptor());
        return new BinStashDbContext(options.Options);
    }

    /// <summary>
    /// InMemory completes every query and save synchronously, so concurrent callers would never
    /// interleave. A real database does; this widens the gap between "checked" and "saved" so a
    /// gate that is not atomic is caught.
    /// </summary>
    private sealed class SlowSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            return result;
        }
    }

    public static TheoryData<string, string, BackgroundJobStatus> EveryPair()
    {
        var data = new TheoryData<string, string, BackgroundJobStatus>();
        foreach (var active in ChunkStoreJobGate.ExclusiveJobTypes)
        foreach (var requested in ChunkStoreJobGate.ExclusiveJobTypes)
        foreach (var status in new[] { BackgroundJobStatus.Pending, BackgroundJobStatus.Running })
            data.Add(active, requested, status);
        return data;
    }

    private async Task<BackgroundJob> SeedJobAsync(string jobType, BackgroundJobStatus status, Guid? storeId = null)
    {
        var job = new BackgroundJob
        {
            Id = Guid.NewGuid(),
            JobType = jobType,
            Status = status,
            JobData = JsonSerializer.Serialize(new { ChunkStoreId = storeId ?? _store.Id }),
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.BackgroundJobs.Add(job);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return job;
    }

    private static object JobDataFor(string jobType, Guid storeId) => jobType switch
    {
        BackgroundJobTypes.ChunkStoreGc => new ChunkStoreGcJobData { ChunkStoreId = storeId },
        BackgroundJobTypes.ChunkStoreRebuild => new ChunkStoreRebuildJobData { ChunkStoreId = storeId },
        BackgroundJobTypes.ChunkStoreVerify => new ChunkStoreVerifyJobData { ChunkStoreId = storeId },
        BackgroundJobTypes.ReleaseUpgrade => new ReleaseUpgradeJobData { ChunkStoreId = storeId, TargetSerializerVersion = 1 },
        _ => throw new ArgumentOutOfRangeException(nameof(jobType))
    };

    // -----------------------------------------------------------------------
    // The gate

    [Theory]
    [MemberData(nameof(EveryPair))]
    public async Task Gate_refuses_every_maintenance_job_while_any_other_is_active_on_the_store(string active, string requested, BackgroundJobStatus status)
    {
        var blocking = await SeedJobAsync(active, status);

        var admission = await _gate.TryEnqueueAsync(_db, _store.Id, requested, JobDataFor(requested, _store.Id), Ct);

        admission.Admitted.Should().BeFalse();
        admission.BlockingJob!.Id.Should().Be(blocking.Id);
        (await _db.BackgroundJobs.CountAsync(Ct)).Should().Be(1, "a refused request writes nothing");
    }

    [Theory]
    [InlineData(BackgroundJobStatus.Completed)]
    [InlineData(BackgroundJobStatus.Failed)]
    [InlineData(BackgroundJobStatus.Cancelled)]
    public async Task Finished_jobs_do_not_block(BackgroundJobStatus status)
    {
        foreach (var type in ChunkStoreJobGate.ExclusiveJobTypes)
            await SeedJobAsync(type, status);

        var admission = await _gate.TryEnqueueAsync(_db, _store.Id, BackgroundJobTypes.ChunkStoreGc, JobDataFor(BackgroundJobTypes.ChunkStoreGc, _store.Id), Ct);

        admission.Admitted.Should().BeTrue();
        var stored = await _db.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == admission.Job!.Id, Ct);
        stored.Status.Should().Be(BackgroundJobStatus.Pending);
        JsonDocument.Parse(stored.JobData!).RootElement.GetProperty("ChunkStoreId").GetGuid().Should().Be(_store.Id);
    }

    [Fact]
    public async Task A_job_on_another_store_or_an_unrelated_job_type_does_not_block()
    {
        await SeedJobAsync(BackgroundJobTypes.ChunkStoreVerify, BackgroundJobStatus.Running, storeId: Guid.NewGuid());
        await SeedJobAsync("SomethingElse", BackgroundJobStatus.Running);

        var admission = await _gate.TryEnqueueAsync(_db, _store.Id, BackgroundJobTypes.ChunkStoreGc, JobDataFor(BackgroundJobTypes.ChunkStoreGc, _store.Id), Ct);

        admission.Admitted.Should().BeTrue();
    }

    [Fact]
    public async Task Two_triggers_arriving_together_admit_exactly_one()
    {
        // Every request gets its own context, as concurrent GraphQL requests and the scheduler do.
        const int triggers = 16;
        var types = ChunkStoreJobGate.ExclusiveJobTypes;

        var results = await Task.WhenAll(Enumerable.Range(0, triggers).Select(async i =>
        {
            await using var db = NewDb(slowSave: true);
            var type = types[i % types.Count];
            return await _gate.TryEnqueueAsync(db, _store.Id, type, JobDataFor(type, _store.Id), Ct);
        }));

        results.Count(static r => r.Admitted).Should().Be(1);
        (await _db.BackgroundJobs.CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task Gate_rejects_a_job_type_it_does_not_govern()
    {
        var act = () => _gate.TryEnqueueAsync(_db, _store.Id, "SomethingElse", new { ChunkStoreId = _store.Id }, Ct);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    // -----------------------------------------------------------------------
    // The four mutations

    private ChunkStoreMutationService NewMutationService(GarbageCollectionOptions? gc = null) => new(
        _db,
        new FixedHttpContextAccessor(),
        new AllowAllAuthorizationService(),
        Options.Create(new StorageSettings()),
        _rebuildChannel,
        _gcChannel,
        _upgradeChannel,
        new NullAuditWriter(),
        storageFactory: null!, // only CreateChunkStoreAsync uses it
        _verifyChannel,
        _gate,
        new StaticMonitor<GarbageCollectionOptions>(gc ?? new GarbageCollectionOptions()));

    private Task<BackgroundJobGql> TriggerAsync(ChunkStoreMutationService service, string jobType) => jobType switch
    {
        BackgroundJobTypes.ChunkStoreGc => service.CollectChunkStoreGarbageAsync(_store.Id, dryRun: false, skipReclaim: false, retentionHours: null, Ct),
        BackgroundJobTypes.ChunkStoreRebuild => service.RebuildChunkStoreAsync(_store.Id, Ct),
        BackgroundJobTypes.ChunkStoreVerify => service.VerifyChunkStoreAsync(_store.Id, Ct),
        BackgroundJobTypes.ReleaseUpgrade => service.UpgradeChunkStoreAsync(_store.Id, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(jobType))
    };

    /// <summary>Drains every worker channel and counts what was queued (single-reader channels have no Count).</summary>
    private int QueuedCount()
        => Drain(_rebuildChannel.Channel.Reader) + Drain(_gcChannel.Channel.Reader) + Drain(_verifyChannel.Channel.Reader) + Drain(_upgradeChannel.Reader);

    private static int Drain(System.Threading.Channels.ChannelReader<Guid> reader)
    {
        var count = 0;
        while (reader.TryRead(out _))
            count++;
        return count;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public async Task Every_mutation_is_refused_while_any_maintenance_job_is_active(string active, string requested, BackgroundJobStatus status)
    {
        var blocking = await SeedJobAsync(active, status);

        var act = () => TriggerAsync(NewMutationService(), requested);

        var thrown = await act.Should().ThrowAsync<GraphQLException>();
        thrown.Which.Message.Should().Contain(ChunkStoreJobGate.Describe(active)).And.Contain(blocking.Id.ToString());
        QueuedCount().Should().Be(0, "a refused job must not reach a worker");
        (await _db.BackgroundJobs.CountAsync(Ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(BackgroundJobTypes.ChunkStoreGc)]
    [InlineData(BackgroundJobTypes.ChunkStoreRebuild)]
    [InlineData(BackgroundJobTypes.ChunkStoreVerify)]
    [InlineData(BackgroundJobTypes.ReleaseUpgrade)]
    public async Task A_mutation_on_an_idle_store_queues_one_pending_job(string requested)
    {
        var gql = await TriggerAsync(NewMutationService(), requested);

        gql.JobType.Should().Be(requested);
        QueuedCount().Should().Be(1);
        var stored = await _db.BackgroundJobs.AsNoTracking().SingleAsync(Ct);
        stored.Id.Should().Be(gql.Id);
        stored.Status.Should().Be(BackgroundJobStatus.Pending);

        // ...and that job now blocks the next trigger of any kind.
        var second = () => TriggerAsync(NewMutationService(), BackgroundJobTypes.ChunkStoreVerify);
        await second.Should().ThrowAsync<GraphQLException>();
    }

    // -----------------------------------------------------------------------
    // The scheduler

    private ChunkStoreGcSchedulerService NewScheduler() => new(
        scopeFactory: null!, // TryQueueRunAsync is handed its context directly
        new StaticMonitor<GarbageCollectionOptions>(new GarbageCollectionOptions()),
        _gcChannel,
        _gate,
        NullLogger<ChunkStoreGcSchedulerService>.Instance);

    [Theory]
    [InlineData(BackgroundJobTypes.ChunkStoreVerify)]
    [InlineData(BackgroundJobTypes.ChunkStoreRebuild)]
    [InlineData(BackgroundJobTypes.ReleaseUpgrade)]
    [InlineData(BackgroundJobTypes.ChunkStoreGc)]
    public async Task Scheduler_skips_a_store_with_an_active_maintenance_job_without_failing(string active)
    {
        await SeedJobAsync(active, BackgroundJobStatus.Running);

        var queued = await NewScheduler().TryQueueRunAsync(_db, new NullAuditWriter(), new GcScheduleOptions(), _store.Id, _store.Name, lastRunStartedAt: null, Ct);

        queued.Should().BeNull();
        _gcChannel.Channel.Reader.TryRead(out _).Should().BeFalse();
        (await _db.BackgroundJobs.CountAsync(j => j.JobType == BackgroundJobTypes.ChunkStoreGc && j.Status == BackgroundJobStatus.Pending, Ct))
            .Should().Be(0);
    }

    [Fact]
    public async Task Scheduler_queues_on_an_idle_store()
    {
        var queued = await NewScheduler().TryQueueRunAsync(_db, new NullAuditWriter(), new GcScheduleOptions(), _store.Id, _store.Name, lastRunStartedAt: null, Ct);

        queued.Should().NotBeNull();
        _gcChannel.Channel.Reader.TryRead(out var id).Should().BeTrue();
        id.Should().Be(queued!.Id);
    }

    // -----------------------------------------------------------------------
    // F21: the retention floor

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(23.9)]
    [InlineData(-1)]
    public async Task A_retention_override_below_the_floor_is_refused_and_queues_nothing(double hours)
    {
        var act = () => NewMutationService().CollectChunkStoreGarbageAsync(_store.Id, dryRun: false, skipReclaim: false, retentionHours: hours, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Message.Should().Contain("at least 24 hours").And.Contain("MinimumRetentionWindow");
        QueuedCount().Should().Be(0);
        (await _db.BackgroundJobs.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_lowered_floor_admits_a_short_retention_but_never_below_an_hour()
    {
        var lowered = new GarbageCollectionOptions { MinimumRetentionWindow = TimeSpan.FromHours(1) };

        var tooShort = () => NewMutationService(lowered).CollectChunkStoreGarbageAsync(_store.Id, false, false, retentionHours: 0.5, Ct);
        await tooShort.Should().ThrowAsync<GraphQLException>();

        var gql = await NewMutationService(lowered).CollectChunkStoreGarbageAsync(_store.Id, false, false, retentionHours: 1, Ct);
        gql.JobType.Should().Be(BackgroundJobTypes.ChunkStoreGc);

        var floorBelowAnHour = () => new GarbageCollectionOptions { MinimumRetentionWindow = TimeSpan.FromMinutes(30), RetentionWindow = TimeSpan.FromHours(1) }.Validate();
        floorBelowAnHour.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(GarbageCollectionOptions.MinimumRetentionWindow));
    }

    [Fact]
    public void A_configured_retention_below_the_floor_fails_validation()
    {
        var act = () => new GarbageCollectionOptions { RetentionWindow = TimeSpan.Zero }.Validate();
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(GarbageCollectionOptions.RetentionWindow));
        new GarbageCollectionOptions().Validate();
    }

    // -----------------------------------------------------------------------
    private sealed class FixedHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Test"))
        };
    }

    /// <summary>Authorization is not under test here; the instance-admin check has its own tests.</summary>
    private sealed class AllowAllAuthorizationService : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(AuthorizationResult.Success());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class NullAuditWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
