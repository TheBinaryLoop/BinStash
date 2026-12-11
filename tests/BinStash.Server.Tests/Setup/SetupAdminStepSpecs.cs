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

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Server.Endpoints;
using BinStash.Server.Services.ChunkStores;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Setup;

/// <summary>
/// The setup wizard's administrator and finish steps over the real endpoints and a real
/// <see cref="UserManager{TUser}"/>. A live test found the admin step creating the account and only
/// then refusing a workspace-admin flag that multi-tenant mode has no workspace for, after which
/// <c>finish</c> closed setup with no instance administrator.
/// </summary>
/// <remarks>
/// The in-memory provider ignores transactions, so these specs prove the validate-first guarantee
/// (nothing is written when the request is refused); the rollback of a failure part-way through the
/// writes is only exercised on PostgreSQL.
/// </remarks>
public sealed class SetupAdminStepSpecs : IAsyncDisposable
{
    private const string Password = "Setup#Passw0rd!";
    private const string Email = "admin@example.test";

    /// <summary>Same fixed id as the authorization tests; InstancePermissionHandler caches it process-wide.</summary>
    private static readonly Guid InstanceAdminRoleId = Guid.Parse("0195c0de-0000-7000-8000-00000000a0a0");

    private static readonly Guid DefaultTenantId = Guid.Parse("0195c0de-0000-7000-8000-0000000000f1");

    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private async Task StartAsync(string mode)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenancy:Mode"] = mode,
            ["Tenancy:DefaultTenantId"] = mode == "Single" ? DefaultTenantId.ToString() : null
        });
        builder.Services.Configure<Configuration.TenancySettings>(builder.Configuration.GetSection("Tenancy"));

        var dbName = Guid.NewGuid().ToString();
        // The admin step runs in a transaction, which the in-memory provider does not support.
        builder.Services.AddDbContext<BinStashDbContext>(o => o
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        builder.Services.AddDataProtection();
        // Same Identity options as Program.cs.
        builder.Services.AddIdentityCore<BinStashUser>(options =>
            {
                options.SignIn.RequireConfirmedAccount = true;
                options.SignIn.RequireConfirmedEmail = true;
                options.User.RequireUniqueEmail = true;
                options.Lockout.AllowedForNewUsers = true;
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<BinStashDbContext>();

        // The setup session itself is not under test: every request carries a setup claim.
        builder.Services.AddAuthentication("Setup")
            .AddScheme<AuthenticationSchemeOptions, SetupSessionHandler>("Setup", _ => { });
        builder.Services.AddAuthorization(options =>
            options.AddPolicy("SetupAuth", p => p.AddAuthenticationSchemes("Setup").RequireAuthenticatedUser().RequireClaim("setup", "true")));

        // Other setup routes take these. They are resolved before the routes' filters run, so they
        // must resolve; any call on them fails, since no spec may reach them.
        builder.Services.AddScoped(_ => DispatchProxy.Create<IChunkStoreService, UnusedService>());
        builder.Services.AddScoped(_ => DispatchProxy.Create<IChunkStoreStorageFactory, UnusedService>());
        builder.Services.AddSingleton<IPasswordHasher<SetupCode>, PasswordHasher<SetupCode>>();

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapSetupEndpoints();
        await _app.StartAsync(Ct);

        _client = _app.GetTestServer().CreateClient();

        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            db.SetupStates.Add(new SetupState { Id = 1, TenancyMode = mode, CurrentStep = "InstanceAdmin" });
            db.Roles.Add(new IdentityRole<Guid> { Id = InstanceAdminRoleId, Name = "InstanceAdmin", NormalizedName = "INSTANCEADMIN" });

            var store = new ChunkStore("primary", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = "/tmp/primary" });
            db.ChunkStores.Add(store);
            db.StorageClasses.Add(new StorageClass { Name = "standard", DisplayName = "Standard", Description = "test" });
            db.StorageClassDefaultMappings.Add(new StorageClassDefaultMapping
            {
                StorageClassName = "standard", ChunkStoreId = store.Id, IsDefault = true, IsEnabled = true, CreatedAt = DateTimeOffset.UtcNow
            });

            if (mode == "Single")
            {
                db.Tenants.Add(new Tenant { Id = DefaultTenantId, Name = "Default", Slug = "default" });
                db.StorageClassMappings.Add(new StorageClassMapping
                {
                    TenantId = DefaultTenantId, StorageClassName = "standard", ChunkStoreId = store.Id,
                    IsDefault = true, IsEnabled = true, CreatedAt = DateTimeOffset.UtcNow
                });
            }

            await db.SaveChangesAsync(Ct);
            return true;
        });
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task<HttpResponseMessage> CreateAdminAsync(bool isTenantAdmin, bool isInstanceAdmin, string password = Password) =>
        _client.PostAsJsonAsync("/api/setup/admin",
            new { isTenantAdmin, isInstanceAdmin, email = Email, password, firstName = "Ada", lastName = "Admin" }, Ct);

    private Task<HttpResponseMessage> FinishAsync() => _client.PostAsJsonAsync("/api/setup/finish", new { }, Ct);

    private Task<int> UserCountAsync() => InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().Users.CountAsync(Ct));

    private Task<SetupState> StateAsync() => InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().SetupStates.AsNoTracking().SingleAsync(Ct));

    private Task<bool> IsInstanceAdminAsync() => InScopeAsync(async sp =>
    {
        var users = sp.GetRequiredService<UserManager<BinStashUser>>();
        var user = await users.FindByEmailAsync(Email);
        return user is not null && await users.IsInRoleAsync(user, "InstanceAdmin");
    });

    private Task<bool> IsTenantAdminAsync() => InScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<BinStashDbContext>();
        var user = await sp.GetRequiredService<UserManager<BinStashUser>>().FindByEmailAsync(Email);
        return user is not null && await db.TenantRoleAssignments.AnyAsync(x => x.TenantId == DefaultTenantId && x.UserId == user.Id && x.RoleName == "TenantAdmin", Ct);
    });

    /// <summary>The account an earlier, unfixed admin step left behind: created, without any role.</summary>
    private Task SeedLeftoverAccountAsync() => InScopeAsync(async sp =>
    {
        var users = sp.GetRequiredService<UserManager<BinStashUser>>();
        var created = await users.CreateAsync(new BinStashUser
        {
            Id = Guid.CreateVersion7(), Email = Email, UserName = Email, EmailConfirmed = true, FirstName = "Ada", LastName = "Admin"
        }, Password);
        created.Succeeded.Should().BeTrue();
        return true;
    });

    private static async Task<string> ProblemDetailAsync(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.GetProperty("detail").GetString()!;
    }

    // -------------------------------------------------------------------------
    // Multi-tenant mode
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Multi_WorkspaceAdminFlag_IsRefusedBeforeAnyAccountIsCreated()
    {
        await StartAsync("Multi");

        var response = await CreateAdminAsync(isTenantAdmin: true, isInstanceAdmin: true);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProblemDetailAsync(response)).Should().Contain("isTenantAdmin");
        (await UserCountAsync()).Should().Be(0);
        (await StateAsync()).CurrentStep.Should().Be("InstanceAdmin");
    }

    [Fact]
    public async Task Multi_AdministratorWhoIsNotAnInstanceAdmin_IsRefused()
    {
        await StartAsync("Multi");

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await UserCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task WeakPassword_IsRefusedWithIdentitysReason_AndNothingIsCreated()
    {
        await StartAsync("Multi");

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true, password: "weak");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProblemDetailAsync(response)).Should().Contain("Passwords must");
        (await UserCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Multi_ValidAdministrator_IsCreatedAsInstanceAdmin_AndSetupFinishes()
    {
        await StartAsync("Multi");

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await IsInstanceAdminAsync()).Should().BeTrue();
        (await StateAsync()).CurrentStep.Should().Be("Review");

        var finish = await FinishAsync();
        finish.StatusCode.Should().Be(HttpStatusCode.OK, await finish.Content.ReadAsStringAsync(Ct));
        (await StateAsync()).IsInitialized.Should().BeTrue();
    }

    [Fact]
    public async Task Finish_WithoutAnInstanceAdmin_IsRefused_AndSendsTheWizardBackToTheAdminStep()
    {
        await StartAsync("Multi");
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            (await db.SetupStates.SingleAsync(Ct)).CurrentStep = "Review";
            await db.SaveChangesAsync(Ct);
            return true;
        });
        // An account exists, but it is no administrator — what the bug left behind.
        await SeedLeftoverAccountAsync();

        var response = await FinishAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProblemDetailAsync(response)).Should().Contain("No instance administrator");
        var state = await StateAsync();
        state.IsInitialized.Should().BeFalse();
        state.CurrentStep.Should().Be("InstanceAdmin");
    }

    [Fact]
    public async Task Retry_AdoptsTheLeftoverAccount_WhenItsPasswordIsGiven()
    {
        await StartAsync("Multi");
        await SeedLeftoverAccountAsync();

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await UserCountAsync()).Should().Be(1);
        (await IsInstanceAdminAsync()).Should().BeTrue();
        (await FinishAsync()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Retry_WithTheWrongPasswordForAnExistingAccount_IsRefused_AndGrantsNothing()
    {
        await StartAsync("Multi");
        await SeedLeftoverAccountAsync();

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true, password: "Another#Passw0rd!");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemDetailAsync(response)).Should().Contain("already exists");
        (await IsInstanceAdminAsync()).Should().BeFalse();
        (await StateAsync()).CurrentStep.Should().Be("InstanceAdmin");
    }

    [Fact]
    public async Task CreatingTheSameAdministratorTwice_RefusesTheSecond_AndChangesNothing()
    {
        await StartAsync("Multi");

        (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        // The account now has a role, so it is no leftover any more: never taken over again.
        (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await UserCountAsync()).Should().Be(1);
        (await IsInstanceAdminAsync()).Should().BeTrue();
    }

    public enum Footprint { InstanceRole, TenantMembership, TenantRole, RepositoryGrant, LockoutDisabled }

    [Theory]
    [InlineData(Footprint.InstanceRole)]
    [InlineData(Footprint.TenantMembership)]
    [InlineData(Footprint.TenantRole)]
    [InlineData(Footprint.RepositoryGrant)]
    [InlineData(Footprint.LockoutDisabled)]
    public async Task AnAccountInUse_IsNeverTakenOver_AndTheRefusalDoesNotRevealThePassword(Footprint footprint)
    {
        await StartAsync("Single");
        await SeedLeftoverAccountAsync();
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            var user = (await users.FindByEmailAsync(Email))!;
            switch (footprint)
            {
                case Footprint.InstanceRole:
                    // Any instance role counts, not only InstanceAdmin.
                    db.Roles.Add(new IdentityRole<Guid> { Id = Guid.NewGuid(), Name = "Auditor", NormalizedName = "AUDITOR" });
                    await db.SaveChangesAsync(Ct);
                    (await users.AddToRoleAsync(user, "Auditor")).Succeeded.Should().BeTrue();
                    break;
                case Footprint.TenantMembership:
                    db.TenantMembers.Add(new TenantMember { TenantId = DefaultTenantId, UserId = user.Id, JoinedAt = DateTimeOffset.UtcNow });
                    break;
                case Footprint.TenantRole:
                    db.TenantRoleAssignments.Add(new TenantRoleAssignment { TenantId = DefaultTenantId, UserId = user.Id, RoleName = "TenantAdmin", GrantedAt = DateTimeOffset.UtcNow });
                    break;
                case Footprint.RepositoryGrant:
                    db.RepositoryRoleAssignments.Add(new RepositoryRoleAssignment
                    {
                        RepositoryId = Guid.NewGuid(), SubjectType = Core.Auth.SubjectType.User, SubjectId = user.Id,
                        RoleName = "Reader", GrantedAt = DateTimeOffset.UtcNow
                    });
                    break;
                case Footprint.LockoutDisabled:
                    (await users.SetLockoutEnabledAsync(user, false)).Succeeded.Should().BeTrue();
                    break;
            }
            await db.SaveChangesAsync(Ct);
            return true;
        });

        var rightPassword = await CreateAdminAsync(isTenantAdmin: true, isInstanceAdmin: true);
        var wrongPassword = await CreateAdminAsync(isTenantAdmin: true, isInstanceAdmin: true, password: "Another#Passw0rd!");

        rightPassword.StatusCode.Should().Be(HttpStatusCode.Conflict);
        wrongPassword.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemDetailAsync(rightPassword)).Should().Be(await ProblemDetailAsync(wrongPassword));
        (await IsInstanceAdminAsync()).Should().BeFalse();
        (await StateAsync()).CurrentStep.Should().Be("InstanceAdmin");
    }

    [Fact]
    public async Task WrongPasswords_CountTowardsLockout_AndALockedAccountIsNotTakenOverEvenWithTheRightPassword()
    {
        await StartAsync("Multi");
        await SeedLeftoverAccountAsync();

        for (var i = 0; i < 5; i++)
            (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true, password: $"Wrong#Passw0rd{i}")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var response = await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true);

        ((int)response.StatusCode).Should().Be(StatusCodes.Status423Locked);
        (await IsInstanceAdminAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AWrongPassword_IsCounted_AndASuccessfulTakeoverResetsTheCount()
    {
        await StartAsync("Multi");
        await SeedLeftoverAccountAsync();

        await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true, password: "Wrong#Passw0rd1");
        (await FailedCountAsync()).Should().Be(1);

        (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FailedCountAsync()).Should().Be(0);
    }

    private Task<int> FailedCountAsync() => InScopeAsync(async sp =>
        (await sp.GetRequiredService<UserManager<BinStashUser>>().FindByEmailAsync(Email))!.AccessFailedCount);

    // -------------------------------------------------------------------------
    // After setup: every setup route but status and logout is closed
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AfterFinish_SetupRoutesAreClosed_EvenToAStillValidSetupSession()
    {
        await StartAsync("Multi");
        (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FinishAsync()).StatusCode.Should().Be(HttpStatusCode.OK);
        var tenantsBefore = await InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().Tenants.CountAsync(Ct));
        var storesBefore = await InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().ChunkStores.CountAsync(Ct));

        var requests = new (string Path, object Body)[]
        {
            ("/api/setup/default-tenant", new { name = "Evil", slug = "evil" }),
            ("/api/setup/chunk-stores/create", new { name = "evil", type = "Local", localPath = "/tmp/evil" }),
            ("/api/setup/chunk-stores", new { type = 0, name = "evil", localPath = "/tmp/evil" }),
            ("/api/setup/tenancy", new { mode = "Single" }),
            ("/api/setup/storage-class", new { storageClasses = new[] { new { name = "evil", displayName = "Evil" } } }),
            ("/api/setup/admin", new { isTenantAdmin = false, isInstanceAdmin = true, email = "evil@example.test", password = Password }),
            ("/api/setup/finish", new { }),
            ("/api/setup/claim", new { code = "x" }),
        };
        foreach (var (path, body) in requests)
        {
            var response = await _client.PostAsJsonAsync(path, body, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, path);
        }
        (await _client.GetAsync("/api/setup/chunk-stores", Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().Tenants.CountAsync(Ct))).Should().Be(tenantsBefore);
        (await InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().ChunkStores.CountAsync(Ct))).Should().Be(storesBefore);
        (await UserCountAsync()).Should().Be(1);

        // Status still answers, but tells the setup session no more than anyone else.
        var status = await _client.GetStringAsync("/api/setup/status", Ct);
        using var json = JsonDocument.Parse(status);
        json.RootElement.GetProperty("isInitialized").GetBoolean().Should().BeTrue();
        json.RootElement.TryGetProperty("data", out _).Should().BeFalse();
        status.Should().NotContain(Email);
    }

    // -------------------------------------------------------------------------
    // Single-tenant mode
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Single_AdministratorOfInstanceAndWorkspace_GoesStraightToReview_AndSetupFinishes()
    {
        await StartAsync("Single");

        var response = await CreateAdminAsync(isTenantAdmin: true, isInstanceAdmin: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await IsInstanceAdminAsync()).Should().BeTrue();
        (await IsTenantAdminAsync()).Should().BeTrue();
        (await StateAsync()).CurrentStep.Should().Be("Review");
        (await FinishAsync()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Single_InstanceAdminOnly_AsksForAWorkspaceAdmin_AndFinishIsRefusedUntilThere()
    {
        await StartAsync("Single");

        (await CreateAdminAsync(isTenantAdmin: false, isInstanceAdmin: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StateAsync()).CurrentStep.Should().Be("TenantAdmin");

        var finish = await FinishAsync();
        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProblemDetailAsync(finish)).Should().Contain("workspace administrator");
        (await StateAsync()).IsInitialized.Should().BeFalse();
    }

    public class UnusedService : DispatchProxy
    {
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotSupportedException($"{targetMethod?.Name} must not be reached.");
    }

    private sealed class SetupSessionHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim("setup", "true")], "Setup");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Setup")));
        }
    }
}
