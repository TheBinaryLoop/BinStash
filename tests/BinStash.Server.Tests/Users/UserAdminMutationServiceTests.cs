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

using System.Security.Claims;
using BinStash.Core.Auditing;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Auth.Tenant;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth;
using BinStash.Server.Auth.Instance;
using BinStash.Server.Auth.Tenant;
using BinStash.Server.Configuration;
using BinStash.Server.GraphQL.Features.Users;
using FluentAssertions;
using HotChocolate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Users;

/// <summary>
/// Instance-admin account administration. The authorization tests run the real
/// <see cref="InstancePermissionHandler"/> and <see cref="TenantPermissionHandler"/> over the test
/// database rather than a stub, so "a tenant admin is refused" is proven against the same rules
/// production evaluates — a stubbed authorization service would only prove the stub was called.
/// </summary>
public sealed class UserAdminMutationServiceTests : IAsyncDisposable
{
    /// <summary>
    /// Fixed on purpose: <see cref="InstancePermissionHandler"/> caches the InstanceAdmin role id in
    /// a static field for the life of the process, so every test database must use the same id.
    /// </summary>
    private static readonly Guid InstanceAdminRoleId = Guid.Parse("0195c0de-0000-7000-8000-00000000a0a0");

    private const string StrongPassword = "Initial-Passw0rd!";

    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _scope;
    private readonly MutableHttpContextAccessor _http = new();
    private readonly RecordingAuditWriter _audit = new();

    /// <summary>Multi-tenant by default, so the existing tests see no automatic tenant join.</summary>
    private TenancySettings _tenancy = new() { Mode = TenancyMode.Multi };

    private BinStashDbContext Db => _scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
    private UserManager<BinStashUser> Users => _scope.ServiceProvider.GetRequiredService<UserManager<BinStashUser>>();
    private UserAdminMutationService Sut => _scope.ServiceProvider.GetRequiredService<UserAdminMutationService>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Seeded principals and targets.
    private BinStashUser _instanceAdmin = null!;
    private BinStashUser _plainUser = null!;
    private BinStashUser _tenantOwner = null!;
    private BinStashUser _otherTenantAdmin = null!;
    private BinStashUser _unconfirmedUser = null!;
    private Tenant _tenant = null!;
    private Tenant _otherTenant = null!;

    public UserAdminMutationServiceTests()
    {
        var services = new ServiceCollection();
        var dbName = Guid.NewGuid().ToString();

        services.AddLogging();
        services.AddDataProtection();
        services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddIdentityCore<BinStashUser>(options =>
            {
                // Same identity options as Program.cs.
                options.SignIn.RequireConfirmedAccount = true;
                options.SignIn.RequireConfirmedEmail = true;
                options.User.RequireUniqueEmail = true;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<BinStashDbContext>()
            .AddDefaultTokenProviders();

        // Same policy names and handlers as Program.cs.
        services.AddAuthorizationCore(options =>
        {
            options.AddPolicy("Permission:Instance:Admin", p => p.AddRequirements(new InstancePermissionRequirement(InstancePermission.Admin)));
            options.AddPolicy("Permission:Tenant:Admin", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Admin)));
            options.AddPolicy("Permission:Tenant:Member", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Member)));
        });
        services.AddScoped<IAuthorizationHandler, InstancePermissionHandler>();
        services.AddScoped<IAuthorizationHandler, TenantPermissionHandler>();

        services.AddSingleton<IHttpContextAccessor>(_http);
        services.AddSingleton<IAuditLogWriter>(_audit);
        services.AddSingleton<IOptionsMonitor<TenancySettings>>(_ => new StaticMonitor<TenancySettings>(() => _tenancy));
        services.AddScoped<TenantJoinService>();
        services.AddScoped<UserAdminMutationService>();

        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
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
        await Db.SaveChangesAsync(Ct);

        _instanceAdmin = await CreateAccountAsync("admin@example.test");
        _plainUser = await CreateAccountAsync("plain@example.test");
        _tenantOwner = await CreateAccountAsync("owner@example.test");
        _otherTenantAdmin = await CreateAccountAsync("other-admin@example.test");
        _unconfirmedUser = await CreateAccountAsync("unconfirmed@example.test", confirmed: false);

        Db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _instanceAdmin.Id, RoleId = InstanceAdminRoleId });

        // The tenant owner created the target tenant and administers it — the strongest
        // tenant-level position there is, and still not an instance admin.
        _tenant = new Tenant { Id = Guid.NewGuid(), Name = "Target", Slug = "target", CreatedByUserId = _tenantOwner.Id, Status = TenantStatus.Active };
        _otherTenant = new Tenant { Id = Guid.NewGuid(), Name = "Other", Slug = "other", CreatedByUserId = _otherTenantAdmin.Id, Status = TenantStatus.Active };
        Db.Tenants.AddRange(_tenant, _otherTenant);

        AddMembership(_tenant.Id, _tenantOwner.Id, TenantRoles.Admin);
        AddMembership(_otherTenant.Id, _otherTenantAdmin.Id, TenantRoles.Admin);

        await Db.SaveChangesAsync(Ct);
    }

    private async Task<BinStashUser> CreateAccountAsync(string email, bool confirmed = true)
    {
        var user = new BinStashUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            UserName = email,
            EmailConfirmed = confirmed,
            FirstName = "Test",
            LastName = "User"
        };
        var result = await Users.CreateAsync(user, StrongPassword);
        result.Succeeded.Should().BeTrue(string.Join(", ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private void AddMembership(Guid tenantId, Guid userId, string role)
    {
        Db.TenantMembers.Add(new TenantMember { TenantId = tenantId, UserId = userId, JoinedAt = DateTimeOffset.UtcNow });
        Db.TenantRoleAssignments.Add(new TenantRoleAssignment { TenantId = tenantId, UserId = userId, RoleName = role, GrantedAt = DateTimeOffset.UtcNow });
    }

    private void ActAs(BinStashUser? user) => _http.SetUser(user?.Id);

    // -------------------------------------------------------------------------
    // Authorization: everyone but an instance admin is refused, and nothing changes
    // -------------------------------------------------------------------------

    public enum Caller
    {
        Anonymous,
        PlainUser,
        OwnerAndAdminOfTargetTenant,
        AdminOfAnotherTenant
    }

    public enum Operation
    {
        CreateUser,
        ConfirmEmail,
        ResetPassword,
        AddToTenant
    }

    public static TheoryData<Caller, Operation> NonAdminCalls()
    {
        var data = new TheoryData<Caller, Operation>();
        foreach (var caller in Enum.GetValues<Caller>())
            foreach (var operation in Enum.GetValues<Operation>())
                data.Add(caller, operation);
        return data;
    }

    [Theory]
    [MemberData(nameof(NonAdminCalls))]
    public async Task NonInstanceAdmin_IsForbidden_AndNothingChanges(Caller caller, Operation operation)
    {
        await SeedAsync();
        var passwordHashBefore = _unconfirmedUser.PasswordHash;
        var userCountBefore = await Db.Users.CountAsync(Ct);
        var memberCountBefore = await Db.TenantMembers.CountAsync(Ct);
        var roleCountBefore = await Db.TenantRoleAssignments.CountAsync(Ct);

        ActAs(caller switch
        {
            Caller.Anonymous => null,
            Caller.PlainUser => _plainUser,
            Caller.OwnerAndAdminOfTargetTenant => _tenantOwner,
            Caller.AdminOfAnotherTenant => _otherTenantAdmin,
            _ => throw new ArgumentOutOfRangeException(nameof(caller))
        });

        Func<Task> act = operation switch
        {
            Operation.CreateUser => () => Sut.CreateUserAsync(new CreateUserInput
            {
                Email = "new@example.test", FirstName = "New", LastName = "User", Password = StrongPassword
            }, Ct),
            Operation.ConfirmEmail => () => Sut.ConfirmUserEmailAsync(_unconfirmedUser.Id, Ct),
            Operation.ResetPassword => () => Sut.ResetUserPasswordAsync(new ResetUserPasswordInput
            {
                UserId = _unconfirmedUser.Id, NewPassword = "Another-Passw0rd!"
            }, Ct),
            // The tenant owner adding someone to their own tenant is the case most likely to be
            // mistaken for "allowed" — it still has to go through the invitation flow.
            Operation.AddToTenant => () => Sut.AddUserToTenantAsync(new AddUserToTenantInput
            {
                UserId = _plainUser.Id, TenantId = _tenant.Id, Roles = [TenantRoles.Admin]
            }, Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var thrown = await act.Should().ThrowAsync<GraphQLException>();
        thrown.Which.Errors.Should().ContainSingle(e => e.Code == "FORBIDDEN");

        _audit.Entries.Should().BeEmpty();
        Db.ChangeTracker.Clear();
        (await Db.Users.CountAsync(Ct)).Should().Be(userCountBefore);
        (await Db.TenantMembers.CountAsync(Ct)).Should().Be(memberCountBefore);
        (await Db.TenantRoleAssignments.CountAsync(Ct)).Should().Be(roleCountBefore);
        var target = await Db.Users.AsNoTracking().SingleAsync(u => u.Id == _unconfirmedUser.Id, Ct);
        target.EmailConfirmed.Should().BeFalse();
        target.PasswordHash.Should().Be(passwordHashBefore);
    }

    [Fact]
    public async Task NonInstanceAdmin_CannotProbeWhetherAnEmailHasAnAccount()
    {
        await SeedAsync();
        ActAs(_tenantOwner);

        // An existing address must produce the same refusal as a new one — the permission check
        // runs before the duplicate check.
        var act = () => Sut.CreateUserAsync(new CreateUserInput
        {
            Email = _plainUser.Email!, FirstName = "X", LastName = "Y", Password = StrongPassword
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "FORBIDDEN");
    }

    // -------------------------------------------------------------------------
    // Create user
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CreateUser_WithPassword_CreatesAConfirmedAccountThatCanSignIn()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "  pilot@example.test ", FirstName = "Pia", MiddleName = " ", LastName = "Pilot", Password = StrongPassword
        }, Ct);

        result.GeneratedPassword.Should().BeNull();
        result.User.Email.Should().Be("pilot@example.test");
        result.User.IsEmailVerified.Should().BeTrue();
        result.User.MiddleName.Should().BeNull();

        var stored = await Users.FindByEmailAsync("pilot@example.test");
        stored.Should().NotBeNull();
        stored!.EmailConfirmed.Should().BeTrue();
        (await Users.CheckPasswordAsync(stored, StrongPassword)).Should().BeTrue();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.UserCreatedByAdmin);
        entry.InstanceScoped.Should().BeTrue();
        entry.TargetId.Should().Be(stored.Id.ToString());
        entry.Metadata!.Values.Should().NotContain(StrongPassword);
    }

    [Fact]
    public async Task CreateUser_WithoutPassword_ReturnsAGeneratedPasswordThatWorks()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "generated@example.test", FirstName = "Gen", LastName = "Erated"
        }, Ct);

        result.GeneratedPassword.Should().NotBeNullOrEmpty();
        var stored = await Users.FindByEmailAsync("generated@example.test");
        (await Users.CheckPasswordAsync(stored!, result.GeneratedPassword!)).Should().BeTrue();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Metadata!["passwordGenerated"].Should().Be(true);
        entry.Metadata.Values.Should().NotContain(result.GeneratedPassword);
    }

    [Fact]
    public async Task CreateUser_WithAnExistingEmail_IsRejected()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.CreateUserAsync(new CreateUserInput
        {
            Email = _plainUser.Email!, FirstName = "Dup", LastName = "Licate", Password = StrongPassword
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateUser_WithAPasswordThePolicyRejects_CreatesNothing()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "weak@example.test", FirstName = "Weak", LastName = "Password", Password = "abc"
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        (await Users.FindByEmailAsync("weak@example.test")).Should().BeNull();
        _audit.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("not-an-email", "First", "Last")]
    [InlineData("ok@example.test", " ", "Last")]
    [InlineData("ok@example.test", "First", "")]
    public async Task CreateUser_WithMissingOrInvalidFields_IsRejected(string email, string firstName, string lastName)
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.CreateUserAsync(new CreateUserInput
        {
            Email = email, FirstName = firstName, LastName = lastName, Password = StrongPassword
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
    }

    [Fact]
    public async Task CreateUser_InSingleTenantMode_JoinsTheDefaultTenantAsAPlainMember_EvenWhenItHasNoAdmin()
    {
        await SeedAsync();
        // A default tenant nobody administers yet: exactly the case in which self-registration
        // would make the joiner its TenantAdmin. An admin-created account must not get that.
        var defaultTenant = new Tenant { Id = Guid.NewGuid(), Name = "Default", Slug = "default", CreatedByUserId = _instanceAdmin.Id, Status = TenantStatus.Active };
        Db.Tenants.Add(defaultTenant);
        await Db.SaveChangesAsync(Ct);
        (await Db.TenantRoleAssignments.AnyAsync(r => r.TenantId == defaultTenant.Id, Ct)).Should().BeFalse();
        _tenancy = new TenancySettings { Mode = TenancyMode.Single, DefaultTenantId = defaultTenant.Id };
        ActAs(_instanceAdmin);

        var result = await Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "single@example.test", FirstName = "Sin", LastName = "Gle", Password = StrongPassword
        }, Ct);

        var userId = result.User.Id;
        Db.ChangeTracker.Clear();
        (await Db.TenantMembers.CountAsync(m => m.UserId == userId, Ct)).Should().Be(1);
        (await Db.TenantMembers.AnyAsync(m => m.UserId == userId && m.TenantId == defaultTenant.Id, Ct)).Should().BeTrue();
        (await Db.TenantRoleAssignments.AnyAsync(r => r.UserId == userId, Ct)).Should().BeFalse();

        // Proven against the real tenant authorization rules: a member, and nothing more.
        var principal = MutableHttpContextAccessor.PrincipalFor(userId);
        var authorization = _scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        (await AuthChecker.CheckTenantPermissionAsync(principal, authorization, defaultTenant.Id, TenantPermission.Member)).Succeeded.Should().BeTrue();
        (await AuthChecker.CheckTenantPermissionAsync(principal, authorization, defaultTenant.Id, TenantPermission.Admin)).Succeeded.Should().BeFalse();

        _audit.Entries.Should().HaveCount(2);
        var created = _audit.Entries.Single(e => e.Action == AuditActions.UserCreatedByAdmin);
        created.InstanceScoped.Should().BeTrue();
        created.Metadata!["tenantId"].Should().Be(defaultTenant.Id);
        var added = _audit.Entries.Single(e => e.Action == AuditActions.MemberAddedByAdmin);
        added.TenantId.Should().Be(defaultTenant.Id);
        added.TargetId.Should().Be(userId.ToString());
        ((string[])added.Metadata!["roles"]!).Should().BeEmpty();
    }

    [Fact]
    public async Task CreateUser_InMultiTenantMode_JoinsNoTenant_EvenWithADefaultTenantConfigured()
    {
        await SeedAsync();
        _tenancy = new TenancySettings { Mode = TenancyMode.Multi, DefaultTenantId = _tenant.Id };
        ActAs(_instanceAdmin);

        var result = await Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "multi@example.test", FirstName = "Mul", LastName = "Ti", Password = StrongPassword
        }, Ct);

        var userId = result.User.Id;
        Db.ChangeTracker.Clear();
        (await Db.TenantMembers.AnyAsync(m => m.UserId == userId, Ct)).Should().BeFalse();
        (await Db.TenantRoleAssignments.AnyAsync(r => r.UserId == userId, Ct)).Should().BeFalse();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.UserCreatedByAdmin);
        entry.Metadata!["tenantId"].Should().BeNull();
    }

    [Fact]
    public async Task CreateUser_InSingleTenantMode_WithAMissingDefaultTenant_StillCreatesTheAccount()
    {
        await SeedAsync();
        // Before the setup wizard has created the default tenant, or after it was deleted.
        _tenancy = new TenancySettings { Mode = TenancyMode.Single, DefaultTenantId = Guid.NewGuid() };
        ActAs(_instanceAdmin);

        var result = await Sut.CreateUserAsync(new CreateUserInput
        {
            Email = "orphan@example.test", FirstName = "Or", LastName = "Phan"
        }, Ct);

        result.GeneratedPassword.Should().NotBeNullOrEmpty();
        Db.ChangeTracker.Clear();
        (await Db.TenantMembers.AnyAsync(m => m.UserId == result.User.Id, Ct)).Should().BeFalse();
        _audit.Entries.Should().ContainSingle().Which.Metadata!["tenantId"].Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // Confirm email
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ConfirmUserEmail_ConfirmsAndAudits()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.ConfirmUserEmailAsync(_unconfirmedUser.Id, Ct);

        result.IsEmailVerified.Should().BeTrue();
        Db.ChangeTracker.Clear();
        (await Db.Users.AsNoTracking().SingleAsync(u => u.Id == _unconfirmedUser.Id, Ct)).EmailConfirmed.Should().BeTrue();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.UserEmailConfirmedByAdmin);
        entry.InstanceScoped.Should().BeTrue();
        entry.TargetId.Should().Be(_unconfirmedUser.Id.ToString());
    }

    [Fact]
    public async Task ConfirmUserEmail_WhenAlreadyConfirmed_IsANoOp()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.ConfirmUserEmailAsync(_plainUser.Id, Ct);

        result.IsEmailVerified.Should().BeTrue();
        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfirmUserEmail_ForAnUnknownUser_IsNotFound()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.ConfirmUserEmailAsync(Guid.NewGuid(), Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "NOT_FOUND");
    }

    // -------------------------------------------------------------------------
    // Reset password
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ResetUserPassword_ReplacesThePassword_RevokesSessions_AndClearsLockout()
    {
        await SeedAsync();

        Db.UserRefreshTokens.AddRange(
            new UserRefreshToken { Id = Guid.NewGuid(), UserId = _plainUser.Id, Token = "a", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) },
            new UserRefreshToken { Id = Guid.NewGuid(), UserId = _plainUser.Id, Token = "b", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) },
            // Someone else's session must survive.
            new UserRefreshToken { Id = Guid.NewGuid(), UserId = _tenantOwner.Id, Token = "c", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) });
        await Db.SaveChangesAsync(Ct);
        await Users.SetLockoutEndDateAsync(_plainUser, DateTimeOffset.UtcNow.AddMinutes(5));

        ActAs(_instanceAdmin);
        const string newPassword = "Brand-New-Passw0rd!";

        var result = await Sut.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = _plainUser.Id, NewPassword = newPassword }, Ct);

        result.GeneratedPassword.Should().BeNull();
        var stored = await Users.FindByIdAsync(_plainUser.Id.ToString());
        (await Users.CheckPasswordAsync(stored!, newPassword)).Should().BeTrue();
        (await Users.CheckPasswordAsync(stored!, StrongPassword)).Should().BeFalse();
        (await Users.IsLockedOutAsync(stored!)).Should().BeFalse();

        Db.ChangeTracker.Clear();
        var tokens = await Db.UserRefreshTokens.AsNoTracking().ToListAsync(Ct);
        tokens.Where(t => t.UserId == _plainUser.Id).Should().OnlyContain(t => t.RevokedAt != null);
        tokens.Single(t => t.UserId == _tenantOwner.Id).RevokedAt.Should().BeNull();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.UserPasswordResetByAdmin);
        entry.InstanceScoped.Should().BeTrue();
        entry.Metadata!["revokedSessions"].Should().Be(2);
        entry.Metadata.Values.Should().NotContain(newPassword);
    }

    [Fact]
    public async Task ResetUserPassword_WithoutPassword_ReturnsAGeneratedPasswordThatWorks()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = _plainUser.Id }, Ct);

        result.GeneratedPassword.Should().NotBeNullOrEmpty();
        var stored = await Users.FindByIdAsync(_plainUser.Id.ToString());
        (await Users.CheckPasswordAsync(stored!, result.GeneratedPassword!)).Should().BeTrue();
    }

    [Fact]
    public async Task ResetUserPassword_ForAnSsoOnlyAccount_IsAllowed_AsTheBreakGlassPath()
    {
        await SeedAsync();
        // What SSO just-in-time provisioning creates: no password, one external login. Self-service
        // reset refuses this account; the admin reset deliberately does not.
        var ssoUser = new BinStashUser
        {
            Id = Guid.NewGuid(), Email = "sso@example.test", UserName = "sso@example.test", EmailConfirmed = true, FirstName = "S", LastName = "O"
        };
        (await Users.CreateAsync(ssoUser)).Succeeded.Should().BeTrue();
        (await Users.AddLoginAsync(ssoUser, new UserLoginInfo("https://idp.example", "sub-sso", "Corp"))).Succeeded.Should().BeTrue();
        ActAs(_instanceAdmin);

        var result = await Sut.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = ssoUser.Id }, Ct);

        var stored = await Users.FindByIdAsync(ssoUser.Id.ToString());
        (await Users.CheckPasswordAsync(stored!, result.GeneratedPassword!)).Should().BeTrue();
        _audit.Entries.Should().ContainSingle().Which.Action.Should().Be(AuditActions.UserPasswordResetByAdmin);
    }

    [Fact]
    public async Task ResetUserPassword_WithAPasswordThePolicyRejects_KeepsTheOldOne()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = _plainUser.Id, NewPassword = "short" }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        var stored = await Users.FindByIdAsync(_plainUser.Id.ToString());
        (await Users.CheckPasswordAsync(stored!, StrongPassword)).Should().BeTrue();
        _audit.Entries.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // Add to tenant
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AddUserToTenant_GrantsMembershipAndRoles_AndAuditsToThatTenant()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var result = await Sut.AddUserToTenantAsync(new AddUserToTenantInput
        {
            UserId = _plainUser.Id, TenantId = _tenant.Id, Roles = ["tenantmember", TenantRoles.Admin, TenantRoles.Admin]
        }, Ct);

        // Normalised to canonical spelling and de-duplicated.
        result.Roles.Should().BeEquivalentTo([TenantRoles.Member, TenantRoles.Admin]);

        // The proof that matters: the tenant authorization rules now let this account in.
        var principal = MutableHttpContextAccessor.PrincipalFor(_plainUser.Id);
        var authorization = _scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        (await AuthChecker.CheckTenantPermissionAsync(principal, authorization, _tenant.Id, TenantPermission.Admin)).Succeeded.Should().BeTrue();
        (await AuthChecker.CheckTenantPermissionAsync(principal, authorization, _otherTenant.Id, TenantPermission.Member)).Succeeded.Should().BeFalse();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.MemberAddedByAdmin);
        entry.TenantId.Should().Be(_tenant.Id);
        entry.TargetId.Should().Be(_plainUser.Id.ToString());
    }

    [Fact]
    public async Task AddUserToTenant_WhenAlreadyAMember_IsRejected()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.AddUserToTenantAsync(new AddUserToTenantInput
        {
            UserId = _tenantOwner.Id, TenantId = _tenant.Id, Roles = [TenantRoles.Member]
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        _audit.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("InstanceAdmin")]
    [InlineData("Owner")]
    [InlineData("")]
    public async Task AddUserToTenant_WithAnUnknownRole_IsRejected(string role)
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.AddUserToTenantAsync(new AddUserToTenantInput
        {
            UserId = _plainUser.Id, TenantId = _tenant.Id, Roles = [role]
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        (await Db.TenantMembers.AnyAsync(m => m.UserId == _plainUser.Id, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task AddUserToTenant_WithNoRoles_IsRejected()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.AddUserToTenantAsync(new AddUserToTenantInput
        {
            UserId = _plainUser.Id, TenantId = _tenant.Id, Roles = []
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
    }

    [Fact]
    public async Task AddUserToTenant_ForAnUnknownTenant_IsNotFound()
    {
        await SeedAsync();
        ActAs(_instanceAdmin);

        var act = () => Sut.AddUserToTenantAsync(new AddUserToTenantInput
        {
            UserId = _plainUser.Id, TenantId = Guid.NewGuid(), Roles = [TenantRoles.Member]
        }, Ct);

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "NOT_FOUND");
    }

    // -------------------------------------------------------------------------
    // Password generator
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GeneratedPasswords_SatisfyAStrictPolicy()
    {
        var options = new PasswordOptions
        {
            RequiredLength = 32,
            RequiredUniqueChars = 12,
            RequireDigit = true,
            RequireLowercase = true,
            RequireUppercase = true,
            RequireNonAlphanumeric = true
        };
        var validator = new PasswordValidator<BinStashUser>();
        var manager = new UserManager<BinStashUser>(
            new NullUserStore(), Options.Create(new IdentityOptions { Password = options }), new PasswordHasher<BinStashUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, null!);

        for (var i = 0; i < 200; i++)
        {
            var password = InitialPasswordGenerator.Generate(options);
            password.Length.Should().BeGreaterThanOrEqualTo(32);
            var result = await validator.ValidateAsync(manager, new BinStashUser(), password);
            result.Succeeded.Should().BeTrue(password);
        }
    }

    // -------------------------------------------------------------------------
    // Stubs
    // -------------------------------------------------------------------------

    private sealed class RecordingAuditWriter : IAuditLogWriter
    {
        public List<AuditEntryDraft> Entries { get; } = [];

        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class MutableHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = new DefaultHttpContext();

        /// <summary>Signs a user in, or with null leaves the request anonymous.</summary>
        public void SetUser(Guid? userId)
            => HttpContext = new DefaultHttpContext { User = userId is null ? new ClaimsPrincipal(new ClaimsIdentity()) : PrincipalFor(userId.Value) };

        public static ClaimsPrincipal PrincipalFor(Guid userId)
            => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"));
    }

    private sealed class StaticMonitor<T>(Func<T> value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value();
        public T Get(string? name) => value();
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>Only so a <see cref="UserManager{TUser}"/> can be constructed for the password validator.</summary>
    private sealed class NullUserStore : IUserStore<BinStashUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(BinStashUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string?> GetNormalizedUserNameAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(BinStashUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IdentityResult> CreateAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> UpdateAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> DeleteAsync(BinStashUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<BinStashUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult<BinStashUser?>(null);
        public Task<BinStashUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<BinStashUser?>(null);
    }
}
