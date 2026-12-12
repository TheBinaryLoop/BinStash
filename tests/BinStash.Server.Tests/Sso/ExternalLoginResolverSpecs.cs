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
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Configuration;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BinStash.Server.Tests.Sso;

/// <summary>
/// The account-linking rules are the security boundary of SSO: an IdP assertion must never be
/// able to land in somebody else's account. Run against a real <see cref="UserManager{TUser}"/>
/// so the lookups (by login, by email) are Identity's own.
/// </summary>
public sealed class ExternalLoginResolverSpecs : IAsyncDisposable
{
    private const string Issuer = "https://idp.example/realms/corp";

    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _scope;
    private readonly Guid _defaultTenantId = Guid.NewGuid();
    private TenancySettings _tenancy = new() { Mode = TenancyMode.Single };
    private OidcSettings _oidc = new();

    public ExternalLoginResolverSpecs()
    {
        var services = new ServiceCollection();
        var dbName = Guid.NewGuid().ToString();
        services.AddLogging();
        services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(dbName));
        // Same Identity options as Program.cs.
        services.AddIdentityCore<BinStashUser>(o =>
            {
                o.SignIn.RequireConfirmedAccount = true;
                o.SignIn.RequireConfirmedEmail = true;
                o.User.RequireUniqueEmail = true;
                o.Lockout.AllowedForNewUsers = true;
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<BinStashDbContext>();
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<TenancySettings>>(_ => new StaticMonitor<TenancySettings>(() => _tenancy));
        services.AddScoped<ExternalLoginResolver>();
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<OidcSettings>>(_ => new StaticMonitor<OidcSettings>(() => _oidc));
        // As if the "keycloak" provider had been registered at startup.
        services.AddSingleton(new OidcRegistrationSnapshot(new Dictionary<string, string> { ["keycloak"] = "fp" }, isDevelopment: false));

        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
        _tenancy = new TenancySettings { Mode = TenancyMode.Single, DefaultTenantId = _defaultTenantId };
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _root.DisposeAsync();
    }

    private ExternalLoginResolver Sut => _scope.ServiceProvider.GetRequiredService<ExternalLoginResolver>();
    private UserManager<BinStashUser> Users => _scope.ServiceProvider.GetRequiredService<UserManager<BinStashUser>>();
    private BinStashDbContext Db => _scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ExternalIdentity Identity(string email = "alice@corp.example", bool verified = true, string subject = "sub-alice") =>
        new("keycloak", Issuer, subject, email, verified, "Alice", "Anders", "Alice Anders");

    private static OidcProviderSettings Provider(Action<OidcProviderSettings>? configure = null)
    {
        var provider = new OidcProviderSettings { Authority = Issuer, ClientId = "binstash" };
        configure?.Invoke(provider);
        return provider;
    }

    private async Task<BinStashUser> SeedUserAsync(string email, bool confirmed = true, bool twoFactor = false, string? role = null)
    {
        var user = new BinStashUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            EmailConfirmed = confirmed,
            TwoFactorEnabled = twoFactor,
            FirstName = "Local",
            LastName = "User"
        };
        (await Users.CreateAsync(user, "Local#Passw0rd!")).Succeeded.Should().BeTrue();

        if (role is not null)
        {
            var roles = _scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole<Guid>(role) { Id = Guid.NewGuid() });
            await Users.AddToRoleAsync(user, role);
        }

        return user;
    }

    private async Task SeedDefaultTenantAsync()
    {
        Db.Tenants.Add(new Tenant { Id = _defaultTenantId, Name = "Default", Slug = "default" });
        await Db.SaveChangesAsync(Ct);
    }

    // ---- existing external login ------------------------------------------------------------

    [Fact]
    public async Task ExistingExternalLogin_ResolvesToLinkedUser_EvenWhenEmailIsUnverifiedOrDifferent()
    {
        var user = await SeedUserAsync("alice@corp.example");
        await Users.AddLoginAsync(user, new UserLoginInfo(Issuer, "sub-alice", "Keycloak"));

        var result = await Sut.ResolveAsync(Identity(email: "renamed@corp.example", verified: false), Provider(), "Keycloak", Ct);

        result.Succeeded.Should().BeTrue();
        result.Outcome.Should().Be(SsoResolutionOutcome.ExistingLogin);
        result.User!.Id.Should().Be(user.Id);
    }

    [Fact]
    public async Task SameSubjectFromDifferentIssuer_IsNotTheSameLogin()
    {
        var user = await SeedUserAsync("alice@corp.example");
        await Users.AddLoginAsync(user, new UserLoginInfo("https://other-idp.example", "sub-alice", "Other"));

        // Unverified email, so it cannot fall through to linking either.
        var result = await Sut.ResolveAsync(Identity(verified: false), Provider(), "Keycloak", Ct);

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().Be(SsoFailure.EmailNotVerified);
    }

    [Fact]
    public async Task ExistingExternalLogin_ForDisabledAccount_IsRefused()
    {
        var user = await SeedUserAsync("alice@corp.example");
        await Users.AddLoginAsync(user, new UserLoginInfo(Issuer, "sub-alice", "Keycloak"));
        user.Status = UserStatus.Disabled;
        await Users.UpdateAsync(user);

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.AccountDisabled);
    }

    [Fact]
    public async Task ExistingExternalLogin_ForLockedOutAccount_IsRefused()
    {
        var user = await SeedUserAsync("alice@corp.example");
        await Users.AddLoginAsync(user, new UserLoginInfo(Issuer, "sub-alice", "Keycloak"));
        await Users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1));

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.LockedOut);
    }

    // ---- linking by email -------------------------------------------------------------------

    [Fact]
    public async Task VerifiedEmail_LinksToExistingConfirmedAccount()
    {
        var user = await SeedUserAsync("alice@corp.example");

        var result = await Sut.ResolveAsync(Identity(email: "ALICE@corp.example"), Provider(), "Keycloak", Ct);

        result.Succeeded.Should().BeTrue();
        result.Outcome.Should().Be(SsoResolutionOutcome.LinkedByVerifiedEmail);
        result.User!.Id.Should().Be(user.Id);
        (await Users.FindByLoginAsync(Issuer, "sub-alice"))!.Id.Should().Be(user.Id);
    }

    [Fact]
    public async Task UnverifiedEmail_DoesNotLink_AndDoesNotProvision()
    {
        var user = await SeedUserAsync("alice@corp.example");

        var result = await Sut.ResolveAsync(Identity(verified: false), Provider(), "Keycloak", Ct);

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().Be(SsoFailure.EmailNotVerified);
        (await Users.GetLoginsAsync(user)).Should().BeEmpty();
        (await Users.Users.CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task UnverifiedEmail_LinksOnlyWhenProviderExplicitlyTrustsIt()
    {
        var user = await SeedUserAsync("alice@corp.example");

        var result = await Sut.ResolveAsync(Identity(verified: false), Provider(p => p.TrustEmailWithoutVerifiedClaim = true), "Entra", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.LinkedByVerifiedEmail);
        result.User!.Id.Should().Be(user.Id);
    }

    [Fact]
    public void TrustingUnverifiedEmail_IsOffByDefault()
    {
        new OidcProviderSettings().TrustEmailWithoutVerifiedClaim.Should().BeFalse();
    }

    [Fact]
    public async Task VerifiedEmail_MatchingUnconfirmedLocalAccount_IsRefused()
    {
        // Pre-hijacking: someone registered the address with their own password and never
        // confirmed it. Linking would let them keep a password into the IdP user's account.
        var user = await SeedUserAsync("alice@corp.example", confirmed: false);

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.UnconfirmedLocalAccount);
        (await Users.GetLoginsAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task VerifiedEmail_MatchingInstanceAdmin_IsNotLinkedImplicitly()
    {
        var admin = await SeedUserAsync("admin@corp.example", role: ExternalLoginResolver.InstanceAdminRole);

        var result = await Sut.ResolveAsync(Identity(email: "admin@corp.example"), Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.PrivilegedAccount);
        (await Users.GetLoginsAsync(admin)).Should().BeEmpty();
    }

    [Fact]
    public async Task VerifiedEmail_MatchingTwoFactorAccount_IsNotLinkedImplicitly()
    {
        var user = await SeedUserAsync("alice@corp.example", twoFactor: true);

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.PrivilegedAccount);
        (await Users.GetLoginsAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task MissingEmail_IsRefused()
    {
        var result = await Sut.ResolveAsync(Identity() with { Email = null }, Provider(), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.MissingEmail);
    }

    [Fact]
    public async Task EmailOutsideAllowedDomains_IsRefused()
    {
        var result = await Sut.ResolveAsync(Identity(email: "mallory@evil.example"), Provider(p => p.AllowedEmailDomains = "corp.example, @sub.corp.example"), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.EmailDomainNotAllowed);
        (await Users.Users.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task EmailInsideAllowedDomains_IsProvisioned()
    {
        var result = await Sut.ResolveAsync(Identity(email: "bob@Sub.Corp.Example", subject: "sub-bob"), Provider(p => p.AllowedEmailDomains = "corp.example @sub.corp.example"), "Keycloak", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.Provisioned);
    }

    // ---- just-in-time provisioning -----------------------------------------------------------

    [Fact]
    public async Task Jit_CreatesConfirmedUserWithLogin_AndJoinsDefaultTenantAsPlainMember()
    {
        await SeedDefaultTenantAsync();

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.Provisioned);
        result.JoinedTenantId.Should().Be(_defaultTenantId);

        var user = result.User!;
        user.EmailConfirmed.Should().BeTrue();
        user.FirstName.Should().Be("Alice");
        user.LastName.Should().Be("Anders");
        (await Users.HasPasswordAsync(user)).Should().BeFalse();
        (await Users.FindByLoginAsync(Issuer, "sub-alice"))!.Id.Should().Be(user.Id);
        (await Users.GetRolesAsync(user)).Should().BeEmpty();

        (await Db.TenantMembers.CountAsync(m => m.UserId == user.Id && m.TenantId == _defaultTenantId, Ct)).Should().Be(1);
        // Lowest privilege: no role assignment at all — not even when this is the first member.
        (await Db.TenantRoleAssignments.CountAsync(r => r.UserId == user.Id, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Jit_Disabled_RefusesUnknownIdentity()
    {
        var result = await Sut.ResolveAsync(Identity(), Provider(p => p.AutoProvision = false), "Keycloak", Ct);

        result.Failure.Should().Be(SsoFailure.ProvisioningDisabled);
        (await Users.Users.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Jit_Disabled_StillLinksVerifiedExistingAccount()
    {
        var user = await SeedUserAsync("alice@corp.example");

        var result = await Sut.ResolveAsync(Identity(), Provider(p => p.AutoProvision = false), "Keycloak", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.LinkedByVerifiedEmail);
        result.User!.Id.Should().Be(user.Id);
    }

    [Fact]
    public void Jit_IsOnByDefault()
    {
        new OidcProviderSettings().AutoProvision.Should().BeTrue();
    }

    [Fact]
    public async Task Jit_UsesProviderDefaultTenant_OverInstanceDefault()
    {
        await SeedDefaultTenantAsync();
        var other = new Tenant { Id = Guid.NewGuid(), Name = "Pilot", Slug = "pilot" };
        Db.Tenants.Add(other);
        await Db.SaveChangesAsync(Ct);

        var result = await Sut.ResolveAsync(Identity(), Provider(p => p.DefaultTenantId = other.Id.ToString()), "Keycloak", Ct);

        result.JoinedTenantId.Should().Be(other.Id);
        (await Db.TenantMembers.Where(m => m.UserId == result.User!.Id).Select(m => m.TenantId).ToListAsync(Ct))
            .Should().Equal(other.Id);
    }

    [Fact]
    public async Task Jit_InMultiTenantMode_WithoutProviderTenant_JoinsNoTenant()
    {
        _tenancy = new TenancySettings { Mode = TenancyMode.Multi, DefaultTenantId = _defaultTenantId };
        await SeedDefaultTenantAsync();

        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.Provisioned);
        result.JoinedTenantId.Should().BeNull();
        (await Db.TenantMembers.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Jit_WithMissingDefaultTenant_StillProvisions_WithoutMembership()
    {
        // Default tenant id configured but no such tenant row.
        var result = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        result.Outcome.Should().Be(SsoResolutionOutcome.Provisioned);
        result.JoinedTenantId.Should().BeNull();
    }

    [Fact]
    public async Task SecondLogin_AfterJit_ResolvesToSameUser()
    {
        var first = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);
        var second = await Sut.ResolveAsync(Identity(), Provider(), "Keycloak", Ct);

        second.Outcome.Should().Be(SsoResolutionOutcome.ExistingLogin);
        second.User!.Id.Should().Be(first.User!.Id);
        (await Users.Users.CountAsync(Ct)).Should().Be(1);
    }

    // ---- SSO-only mode ------------------------------------------------------------------------

    private OidcSettings SsoOnly(bool disablePassword, bool providerEnabled = true) => new()
    {
        DisablePasswordLoginForNonAdmins = disablePassword,
        Providers = { ["keycloak"] = Provider(p => p.Enabled = providerEnabled) }
    };

    [Fact]
    public async Task PasswordLogin_IsAllowed_WhenSsoOnlyIsOff()
    {
        var user = await SeedUserAsync("alice@corp.example");
        _oidc = SsoOnly(disablePassword: false);

        (await Endpoints.IdentityEndpoints.IsPasswordLoginDisabledAsync(_scope.ServiceProvider, Users, user)).Should().BeFalse();
    }

    [Fact]
    public async Task PasswordLogin_IsDisabledForNonAdmins_WhenSsoOnlyIsOn()
    {
        var user = await SeedUserAsync("alice@corp.example");
        _oidc = SsoOnly(disablePassword: true);

        (await Endpoints.IdentityEndpoints.IsPasswordLoginDisabledAsync(_scope.ServiceProvider, Users, user)).Should().BeTrue();
    }

    [Fact]
    public async Task PasswordLogin_StaysAvailableForInstanceAdmins_AsBreakGlass()
    {
        var admin = await SeedUserAsync("admin@corp.example", role: ExternalLoginResolver.InstanceAdminRole);
        _oidc = SsoOnly(disablePassword: true);

        (await Endpoints.IdentityEndpoints.IsPasswordLoginDisabledAsync(_scope.ServiceProvider, Users, admin)).Should().BeFalse();
    }

    [Fact]
    public async Task PasswordLogin_StaysAvailable_WhenNoProviderIsActive()
    {
        var user = await SeedUserAsync("alice@corp.example");
        _oidc = SsoOnly(disablePassword: true, providerEnabled: false);

        (await Endpoints.IdentityEndpoints.IsPasswordLoginDisabledAsync(_scope.ServiceProvider, Users, user)).Should().BeFalse();
    }

    // ---- claim parsing -----------------------------------------------------------------------

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("1", false)]
    [InlineData("yes", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void EmailVerified_OnlyAnExplicitTrueCounts(string? value, bool expected)
    {
        ExternalIdentity.IsTrue(value).Should().Be(expected);
    }

    [Fact]
    public void FromPrincipal_UsesConfiguredClaimMappings_AndRequiresIssuerAndSubject()
    {
        var provider = new OidcProviderSettings { EmailClaim = "upn", EmailVerifiedClaim = "xms_edov" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(OidcAuthenticationExtensions.IssuerClaim, Issuer),
            new Claim("sub", "abc"),
            new Claim("upn", "carol@corp.example"),
            new Claim("email", "ignored@corp.example"),
            new Claim("xms_edov", "True")
        ], "test"));

        var identity = ExternalIdentity.FromPrincipal(principal, "entra", provider)!;
        identity.Email.Should().Be("carol@corp.example");
        identity.EmailVerified.Should().BeTrue();
        identity.Issuer.Should().Be(Issuer);

        var noIssuer = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "abc")], "test"));
        ExternalIdentity.FromPrincipal(noIssuer, "entra", provider).Should().BeNull();
    }

    [Theory]
    [InlineData("Ada", "Lovelace", null, "Ada", "Lovelace")]
    [InlineData(null, null, "Grace Brewster Hopper", "Grace", "Brewster Hopper")]
    [InlineData(null, null, null, "dave", "")]
    public void Names_FallBackSensibly(string? given, string? family, string? name, string expectedFirst, string expectedLast)
    {
        var identity = new ExternalIdentity("k", Issuer, "s", "dave@corp.example", true, given, family, name);
        ExternalLoginResolver.ResolveNames(identity).Should().Be((expectedFirst, expectedLast));
    }

    private sealed class StaticMonitor<T>(Func<T> value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value();
        public T Get(string? name) => value();
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
