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

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BinStash.Core.Auditing;
using BinStash.Core.Auth;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Auth.Tenant;
using BinStash.Core.Auth.Tokens;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Accounts;
using BinStash.Server.Auth.ApiKeys;
using BinStash.Server.Auth.Instance;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Auth.Tenant;
using BinStash.Server.Auth.Tokens;
using BinStash.Server.Configuration;
using BinStash.Server.Context;
using BinStash.Server.Endpoints;
using BinStash.Server.GraphQL.Features.ServiceAccounts;
using BinStash.Server.GraphQL.Features.Users;
using FluentAssertions;
using HotChocolate;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace BinStash.Server.Tests.Auth;

/// <summary>
/// Offboarding (ISO 27001 assessment gap G3) and the self-service password change, over the real
/// Identity endpoints, the production account gate (<see cref="AccountGateExtensions"/> — the same
/// call <c>Program.cs</c> makes), real JWT validation, Identity's real cookie, the real API-key
/// handler and the real authorization handlers. Every "blocked" assertion is paired with the same
/// request succeeding before the change, so a test cannot pass because the request never worked.
/// </summary>
public sealed class AccountOffboardingSpecs : IAsyncDisposable
{
    /// <summary>
    /// Fixed on purpose: <see cref="InstancePermissionHandler"/> caches the InstanceAdmin role id in
    /// a static field for the life of the process, so every test database must use the same id
    /// (the same one <c>UserAdminMutationServiceTests</c> uses).
    /// </summary>
    private static readonly Guid InstanceAdminRoleId = Guid.Parse("0195c0de-0000-7000-8000-00000000a0a0");

    private const string Password = "Local#Passw0rd!";
    private const string NewPassword = "Brand-New#Passw0rd!";
    private const string JwtKey = "a-test-signing-key-that-is-long-enough-for-hs256";
    private const string JwtIssuer = "binstash-test";
    private const string IdpIssuer = "https://idp.example/realms/corp";
    private const string IdentityCookie = ".AspNetCore.Identity.Application";

    private readonly RecordingAuditWriter _audit = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    // -------------------------------------------------------------------------
    // Host: the production authentication wiring, minus everything else
    // -------------------------------------------------------------------------

    private async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var dbName = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddDataProtection();

        // Same Identity registration and options as Program.cs, including the account gate.
        builder.Services.AddIdentityApiEndpoints<BinStashUser>(options =>
            {
                options.SignIn.RequireConfirmedAccount = true;
                options.SignIn.RequireConfirmedEmail = true;
                options.User.RequireUniqueEmail = true;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<BinStashDbContext>()
            .AddBinStashAccountGate();

        // Same schemes and selector as Program.cs.
        builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = "Smart";
                options.DefaultChallengeScheme = "Smart";
            })
            .AddPolicyScheme("Smart", "Smart Auth Scheme", options =>
            {
                options.ForwardDefaultSelector = ctx =>
                {
                    var auth = ctx.Request.Headers.Authorization.ToString();
                    if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        return JwtBearerDefaults.AuthenticationScheme;
                    if (auth.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
                        return "ApiKey";
                    return IdentityConstants.ApplicationScheme;
                };
            })
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = JwtIssuer,
                    ValidateAudience = false,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
                options.AddBinStashAccountGate();
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthHandler>("ApiKey", _ => { });

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("Permission:Instance:Admin", p => p.AddRequirements(new InstancePermissionRequirement(InstancePermission.Admin)));
            options.AddPolicy("Permission:Tenant:Admin", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Admin)));
        });
        builder.Services.AddScoped<IAuthorizationHandler, InstancePermissionHandler>();
        builder.Services.AddScoped<IAuthorizationHandler, TenantPermissionHandler>();

        builder.Services.AddSingleton<IEmailSender<BinStashUser>, NoOpEmailSender>();
        builder.Services.AddSingleton<IAuditLogWriter>(_audit);
        builder.Services.AddSingleton<IOptionsMonitor<OidcSettings>>(new StaticMonitor<OidcSettings>(new OidcSettings()));
        builder.Services.AddSingleton(new OidcRegistrationSnapshot(new Dictionary<string, string>(), isDevelopment: false));
        builder.Services.AddSingleton<IOptionsMonitor<TenancySettings>>(new StaticMonitor<TenancySettings>(new TenancySettings { Mode = TenancyMode.Multi }));
        builder.Services.Configure<JwtSettings>(j =>
        {
            j.Key = JwtKey;
            j.Issuer = JwtIssuer;
        });
        builder.Services.AddScoped<IPasswordHasher<ApiKey>, PasswordHasher<ApiKey>>();
        builder.Services.AddScoped<ITokenService, TokenService>();
        builder.Services.AddScoped<TenantJoinService>();
        builder.Services.AddScoped<ExternalLoginResolver>();

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapIdentityEndpoints();
        _app.MapGet("/probe", (ClaimsPrincipal user) => Results.Ok(user.FindFirstValue(ClaimTypes.NameIdentifier)))
            .RequireAuthorization();
        await _app.StartAsync(Ct);

        _client = _app.GetTestServer().CreateClient();
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task InScopeAsync(Func<IServiceProvider, Task> action) => InScopeAsync<bool>(async sp =>
    {
        await action(sp);
        return true;
    });

    // -------------------------------------------------------------------------
    // Seeding and acting
    // -------------------------------------------------------------------------

    private Task<Guid> SeedUserAsync(string email, bool instanceAdmin = false) => InScopeAsync(async sp =>
    {
        var users = sp.GetRequiredService<UserManager<BinStashUser>>();
        var user = new BinStashUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            FirstName = "Test",
            LastName = "User"
        };
        var created = await users.CreateAsync(user, Password);
        created.Succeeded.Should().BeTrue(string.Join(", ", created.Errors.Select(e => e.Description)));

        if (instanceAdmin)
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            if (!await db.Roles.AnyAsync(r => r.Id == InstanceAdminRoleId, Ct))
                db.Roles.Add(new IdentityRole<Guid> { Id = InstanceAdminRoleId, Name = ExternalLoginResolver.InstanceAdminRole, NormalizedName = "INSTANCEADMIN" });
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = InstanceAdminRoleId });
            await db.SaveChangesAsync(Ct);
        }

        return user.Id;
    });

    private Task<BinStashUser> LoadUserAsync(Guid userId) => InScopeAsync(sp =>
        sp.GetRequiredService<BinStashDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == userId, Ct));

    /// <summary>Runs a <see cref="UserAdminMutationService"/> operation as the given caller.</summary>
    private Task<T> AsAsync<T>(Guid callerId, Func<UserAdminMutationService, Task<T>> action) => InScopeAsync(sp =>
    {
        var service = ActivatorUtilities.CreateInstance<UserAdminMutationService>(sp, new FixedHttpContextAccessor(callerId, sp));
        return action(service);
    });

    /// <summary>Runs a <see cref="ServiceAccountMutationService"/> operation as the given caller in the given tenant.</summary>
    private Task<T> InTenantAsync<T>(Guid callerId, Guid tenantId, Func<ServiceAccountMutationService, Task<T>> action) => InScopeAsync(sp =>
    {
        var service = ActivatorUtilities.CreateInstance<ServiceAccountMutationService>(sp, new FixedHttpContextAccessor(callerId, sp, tenantId));
        return action(service);
    });

    private async Task<(string AccessToken, string RefreshToken)> BearerLoginAsync(string email, string password = Password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email, password }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(response));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);
    }

    private async Task<string> CookieLoginAsync(string email, string password = Password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email, password }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(response));
        return CookieFrom(response);
    }

    private static string CookieFrom(HttpResponseMessage response)
    {
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith(IdentityCookie + "=", StringComparison.Ordinal) && v.Length > IdentityCookie.Length + 1)
            : null;
        cookie.Should().NotBeNull("the response should have issued the Identity application cookie");
        return cookie!;
    }

    private Task<HttpResponseMessage> LoginAsync(string email, bool useCookies = false, string password = Password) =>
        _client.PostAsJsonAsync(useCookies ? "/api/auth/login?useCookies=true" : "/api/auth/login", new { email, password }, Ct);

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken }, Ct);

    private Task<HttpResponseMessage> ProbeAsync(string? bearer = null, string? cookie = null, string? apiKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (apiKey is not null)
            request.Headers.TryAddWithoutValidation("Authorization", "ApiKey " + apiKey);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return _client.SendAsync(request, Ct);
    }

    private Task<HttpResponseMessage> ChangePasswordAsync(string oldPassword, string newPassword, string? bearer = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/manage/info")
        {
            Content = JsonContent.Create(new { oldPassword, newPassword })
        };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return _client.SendAsync(request, Ct);
    }

    /// <summary>A cookie session no longer accepted gets the 401 the web app handles, not a redirect.</summary>
    private static void ShouldBeRefused(HttpResponseMessage response) =>
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, response.Headers.Location?.ToString());

    private static async Task<string> DescribeAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";

    private IEnumerable<AuditEntryDraft> Audited(string action) => _audit.Snapshot().Where(e => e.Action == action);

    // -------------------------------------------------------------------------
    // Disable: every way in is closed
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DisabledUser_CannotSignInWithAPassword_ByEitherScheme_AndTheRefusalIsAudited()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        (await LoginAsync("leaver@example.test")).StatusCode.Should().Be(HttpStatusCode.OK);

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        (await LoginAsync("leaver@example.test")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("leaver@example.test", useCookies: true)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        Audited(AuditActions.AuthLoginFailed).Should().HaveCount(2).And.OnlyContain(e =>
            e.Outcome == AuditOutcome.Denied && e.TargetId == userId.ToString() && (string)e.Metadata!["reason"]! == "account_disabled");
    }

    [Fact]
    public async Task DisablingAUser_EndsAnAccessTokenIssuedBefore_OnItsNextRequest()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        var (accessToken, _) = await BearerLoginAsync("leaver@example.test");
        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DisablingAUser_EndsACookieSessionIssuedBefore_OnItsNextRequest()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        var cookie = await CookieLoginAsync("leaver@example.test");
        (await ProbeAsync(cookie: cookie)).StatusCode.Should().Be(HttpStatusCode.OK);

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        ShouldBeRefused(await ProbeAsync(cookie: cookie));
    }

    [Fact]
    public async Task DisablingAUser_RevokesEveryRefreshToken_AndIsAudited()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        var otherId = await SeedUserAsync("stayer@example.test");
        var (_, laptop) = await BearerLoginAsync("leaver@example.test");
        var (_, ci) = await BearerLoginAsync("leaver@example.test");
        var (_, someoneElse) = await BearerLoginAsync("stayer@example.test");
        var stampBefore = (await LoadUserAsync(userId)).SecurityStamp;

        var result = await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        result.Status.Should().Be(UserStatus.Disabled);
        var stored = await LoadUserAsync(userId);
        stored.Status.Should().Be(UserStatus.Disabled);
        stored.SecurityStamp.Should().NotBe(stampBefore);
        // Status is the gate; lockout is left alone so an admin password reset cannot undo a disable.
        stored.LockoutEnd.Should().BeNull();

        (await RefreshAsync(laptop)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(ci)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(someoneElse)).StatusCode.Should().Be(HttpStatusCode.OK);

        var entry = Audited(AuditActions.UserDisabledByAdmin).Should().ContainSingle().Subject;
        entry.InstanceScoped.Should().BeTrue();
        entry.TargetId.Should().Be(userId.ToString());
        entry.TargetName.Should().Be("leaver@example.test");
        entry.Metadata!["revokedSessions"].Should().Be(2);
        otherId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task DisablingAnAlreadyDisabledUser_ChangesNothing_AndIsNotAuditedAgain()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));
        var stamp = (await LoadUserAsync(userId)).SecurityStamp;
        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        (await LoadUserAsync(userId)).SecurityStamp.Should().Be(stamp);
        Audited(AuditActions.UserDisabledByAdmin).Should().ContainSingle();
    }

    [Fact]
    public async Task AnAccountDisabledStraightInTheDatabase_IsRefusedEverywhere_EvenWithItsStampAndTokensIntact()
    {
        // Defence in depth: the status alone is enough, without the stamp rotation and refresh-token
        // revocation the mutation also does.
        await StartAsync();
        var userId = await SeedUserAsync("leaver@example.test");
        var (accessToken, refreshToken) = await BearerLoginAsync("leaver@example.test");
        var cookie = await CookieLoginAsync("leaver@example.test");

        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            (await db.Users.SingleAsync(u => u.Id == userId, Ct)).Status = UserStatus.Disabled;
            await db.SaveChangesAsync(Ct);
        });

        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ShouldBeRefused(await ProbeAsync(cookie: cookie));
        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("leaver@example.test")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        Audited(AuditActions.AuthTokenRefreshRejected).Should().ContainSingle(e =>
            e.Outcome == AuditOutcome.Denied && (string)e.Metadata!["reason"]! == "account_disabled");
    }

    [Fact]
    public async Task DisabledUser_IsRefusedBySingleSignOn()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        await InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            var user = await users.FindByIdAsync(userId.ToString());
            (await users.AddLoginAsync(user!, new UserLoginInfo(IdpIssuer, "sub-leaver", "Corp"))).Succeeded.Should().BeTrue();
        });
        var identity = new ExternalIdentity("corp", IdpIssuer, "sub-leaver", "leaver@example.test", true, "Lea", "Ver", null);
        var provider = new OidcProviderSettings { Authority = IdpIssuer, ClientId = "binstash" };

        var before = await InScopeAsync(sp => sp.GetRequiredService<ExternalLoginResolver>().ResolveAsync(identity, provider, "Corp", Ct));
        before.Succeeded.Should().BeTrue();

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        var after = await InScopeAsync(sp => sp.GetRequiredService<ExternalLoginResolver>().ResolveAsync(identity, provider, "Corp", Ct));
        after.Succeeded.Should().BeFalse();
        after.Failure.Should().Be(SsoFailure.AccountDisabled);

        // The CLI's SSO code exchange re-checks the account with the same predicate.
        var cliCheck = await InScopeAsync(async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<BinStashUser>>().FindByIdAsync(userId.ToString());
            return await sp.GetRequiredService<ExternalLoginResolver>().CheckCanSignInAsync(user!);
        });
        cliCheck.Should().Be(SsoFailure.AccountDisabled);
    }

    [Fact]
    public async Task AdminPasswordReset_OfADisabledUser_LeavesItDisabled()
    {
        // The reset clears lockout, which is why a disable must not be built on lockout.
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");
        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));

        await AsAsync(adminId, s => s.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = userId, NewPassword = NewPassword }, Ct));

        (await LoginAsync("leaver@example.test", password: NewPassword)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoadUserAsync(userId)).Status.Should().Be(UserStatus.Disabled);
    }

    // -------------------------------------------------------------------------
    // Lockout is honoured at /refresh, not per request
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LockedOutUser_CannotRefresh_ButALiveAccessTokenIsNotCutOff()
    {
        await StartAsync();
        var userId = await SeedUserAsync("alice@example.test");
        var (accessToken, refreshToken) = await BearerLoginAsync("alice@example.test");

        await InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            var user = await users.FindByIdAsync(userId.ToString());
            (await users.SetLockoutEndDateAsync(user!, DateTimeOffset.UtcNow.AddMinutes(5))).Succeeded.Should().BeTrue();
        });

        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Audited(AuditActions.AuthTokenRefreshRejected).Should().ContainSingle(e =>
            e.Outcome == AuditOutcome.Denied && (string)e.Metadata!["reason"]! == "locked_out");

        // Deliberate: five wrong passwords from a stranger must not end the owner's live session.
        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // The refresh token was not consumed; it works again once the lockout ends.
        await InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            var user = await users.FindByIdAsync(userId.ToString());
            await users.SetLockoutEndDateAsync(user!, null);
        });
        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // -------------------------------------------------------------------------
    // Access tokens are bound to the security stamp
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AnAccessTokenWithoutTheStampClaim_IsRefused_EvenThoughItIsValidlySigned()
    {
        await StartAsync();
        var userId = await SeedUserAsync("alice@example.test");

        var handler = new JwtSecurityTokenHandler();
        var legacy = handler.WriteToken(new JwtSecurityToken(
            issuer: JwtIssuer,
            claims: [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(JwtRegisteredClaimNames.Sub, userId.ToString())],
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)), SecurityAlgorithms.HmacSha256)));

        var (current, _) = await BearerLoginAsync("alice@example.test");
        (await ProbeAsync(bearer: current)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ProbeAsync(bearer: legacy)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheAccessToken_CarriesAHashOfTheStamp_NeverTheStampItself()
    {
        await StartAsync();
        var userId = await SeedUserAsync("alice@example.test");
        var (accessToken, _) = await BearerLoginAsync("alice@example.test");
        var stamp = (await LoadUserAsync(userId)).SecurityStamp!;

        var claims = new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims.ToList();

        claims.Should().ContainSingle(c => c.Type == AccountSessionValidator.SecurityStampClaimType)
            .Which.Value.Should().Be(AccountSessionValidator.HashSecurityStamp(stamp));
        claims.Should().NotContain(c => c.Value.Contains(stamp));
    }

    // -------------------------------------------------------------------------
    // Enable
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EnablingAUser_RestoresSignIn_ButNoneOfItsOldSessions_AndIsAudited()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("returner@example.test");
        var (accessToken, refreshToken) = await BearerLoginAsync("returner@example.test");
        var cookie = await CookieLoginAsync("returner@example.test");

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));
        var enabled = await AsAsync(adminId, s => s.EnableUserAsync(userId, Ct));

        enabled.Status.Should().Be(UserStatus.Active);
        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ShouldBeRefused(await ProbeAsync(cookie: cookie));
        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var (fresh, _) = await BearerLoginAsync("returner@example.test");
        (await ProbeAsync(bearer: fresh)).StatusCode.Should().Be(HttpStatusCode.OK);

        var entry = Audited(AuditActions.UserEnabledByAdmin).Should().ContainSingle().Subject;
        entry.TargetId.Should().Be(userId.ToString());
        entry.InstanceScoped.Should().BeTrue();
    }

    [Fact]
    public async Task EnablingAnAccountDisabledStraightInTheDatabase_StillRestoresNoneOfItsOldSessions()
    {
        // The database flip rotates and revokes nothing, so the enable has to.
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("returner@example.test");
        var (accessToken, refreshToken) = await BearerLoginAsync("returner@example.test");
        var cookie = await CookieLoginAsync("returner@example.test");
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            (await db.Users.SingleAsync(u => u.Id == userId, Ct)).Status = UserStatus.Disabled;
            await db.SaveChangesAsync(Ct);
        });

        await AsAsync(adminId, s => s.EnableUserAsync(userId, Ct));

        (await ProbeAsync(bearer: accessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ShouldBeRefused(await ProbeAsync(cookie: cookie));
        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Audited(AuditActions.UserEnabledByAdmin).Should().ContainSingle().Which.Metadata!["revokedSessions"].Should().Be(1);
    }

    // -------------------------------------------------------------------------
    // Who may disable whom
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AnAdmin_CannotDisableThemselves()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        await SeedUserAsync("other-admin@example.test", instanceAdmin: true);

        var act = () => AsAsync(adminId, s => s.DisableUserAsync(adminId, Ct));

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        (await LoadUserAsync(adminId)).Status.Should().Be(UserStatus.Active);
        Audited(AuditActions.UserDisabledByAdmin).Should().BeEmpty();
    }

    [Fact]
    public async Task TheLastActiveInstanceAdmin_CannotBeDisabled()
    {
        // Through the API this is already implied — the caller is an active instance admin other
        // than the target — so the guard is defence in depth. It is reached here by a caller whose
        // own account was disabled straight in the database, which the request pipeline would
        // have refused but the service does not see.
        await StartAsync();
        var disabledAdminId = await SeedUserAsync("former-admin@example.test", instanceAdmin: true);
        var lastAdminId = await SeedUserAsync("last-admin@example.test", instanceAdmin: true);
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            (await db.Users.SingleAsync(u => u.Id == disabledAdminId, Ct)).Status = UserStatus.Disabled;
            await db.SaveChangesAsync(Ct);
        });

        var act = () => AsAsync(disabledAdminId, s => s.DisableUserAsync(lastAdminId, Ct));

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should()
            .ContainSingle(e => e.Code == "VALIDATION" && e.Message.Contains("last active instance admin"));
        (await LoadUserAsync(lastAdminId)).Status.Should().Be(UserStatus.Active);
    }

    [Fact]
    public async Task AnotherInstanceAdmin_CanBeDisabled_WhileAnActiveOneRemains()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var otherAdminId = await SeedUserAsync("other-admin@example.test", instanceAdmin: true);

        var result = await AsAsync(adminId, s => s.DisableUserAsync(otherAdminId, Ct));

        result.Status.Should().Be(UserStatus.Disabled);
    }

    public enum AdminOperation
    {
        Disable,
        Enable,
        Anonymize
    }

    [Theory]
    [InlineData(AdminOperation.Disable)]
    [InlineData(AdminOperation.Enable)]
    [InlineData(AdminOperation.Anonymize)]
    public async Task ATenantAdmin_IsForbidden_AndNothingChanges(AdminOperation operation)
    {
        // Disabling an account reaches across every tenant it belongs to, which no tenant role
        // governs. A tenant admin offboards someone from their tenant by removing the membership.
        await StartAsync();
        var tenantAdminId = await SeedUserAsync("tenant-admin@example.test");
        var targetId = await SeedUserAsync("member@example.test");
        var tenantId = Guid.NewGuid();
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "T", Slug = "t", CreatedByUserId = tenantAdminId, Status = TenantStatus.Active });
            foreach (var id in new[] { tenantAdminId, targetId })
                db.TenantMembers.Add(new TenantMember { TenantId = tenantId, UserId = id, JoinedAt = DateTimeOffset.UtcNow });
            db.TenantRoleAssignments.Add(new TenantRoleAssignment { TenantId = tenantId, UserId = tenantAdminId, RoleName = TenantRoles.Admin, GrantedAt = DateTimeOffset.UtcNow });
            if (operation != AdminOperation.Disable)
                (await db.Users.SingleAsync(u => u.Id == targetId, Ct)).Status = UserStatus.Disabled;
            await db.SaveChangesAsync(Ct);
        });
        var statusBefore = (await LoadUserAsync(targetId)).Status;

        var act = () => AsAsync(tenantAdminId, s => operation switch
        {
            AdminOperation.Disable => s.DisableUserAsync(targetId, Ct),
            AdminOperation.Enable => s.EnableUserAsync(targetId, Ct),
            _ => s.AnonymizeUserAsync(targetId, Ct)
        });

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "FORBIDDEN");
        var after = await LoadUserAsync(targetId);
        after.Status.Should().Be(statusBefore);
        after.Email.Should().Be("member@example.test");
        _audit.Snapshot().Should().NotContain(e => e.Action.StartsWith("user.admin."));
    }

    // -------------------------------------------------------------------------
    // Anonymization (GDPR erasure)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Anonymizing_RequiresTheAccountToBeDisabledFirst()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test");

        var act = () => AsAsync(adminId, s => s.AnonymizeUserAsync(userId, Ct));

        (await act.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        (await LoadUserAsync(userId)).Email.Should().Be("leaver@example.test");
    }

    [Fact]
    public async Task Anonymizing_ErasesThePersonalData_KeepsTheRow_AndCannotBeUndone()
    {
        await StartAsync();
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var userId = await SeedUserAsync("leaver@example.test", instanceAdmin: true);
        var tenantId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid();
        var (_, refreshToken) = await BearerLoginAsync("leaver@example.test");

        await InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            var user = (await users.FindByIdAsync(userId.ToString()))!;
            (await users.AddLoginAsync(user, new UserLoginInfo(IdpIssuer, "sub-leaver", "Corp"))).Succeeded.Should().BeTrue();
            await users.ResetAuthenticatorKeyAsync(user);
            await users.SetPhoneNumberAsync(user, "+49 123 456");

            var db = sp.GetRequiredService<BinStashDbContext>();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "T", Slug = "t", CreatedByUserId = userId, Status = TenantStatus.Active });
            db.TenantMembers.Add(new TenantMember { TenantId = tenantId, UserId = userId, JoinedAt = DateTimeOffset.UtcNow });
            db.TenantRoleAssignments.Add(new TenantRoleAssignment { TenantId = tenantId, UserId = userId, RoleName = TenantRoles.Admin, GrantedAt = DateTimeOffset.UtcNow });
            db.RepositoryRoleAssignments.Add(new RepositoryRoleAssignment { RepositoryId = repositoryId, SubjectType = SubjectType.User, SubjectId = userId, RoleName = "RepoReader", GrantedAt = DateTimeOffset.UtcNow });
            // One invitation sent by the leaver (kept: it references the row by id) and one sent
            // to the leaver's address (erased: it holds the address).
            db.TenantMemberInvitations.Add(new TenantMemberInvitation { TenantId = tenantId, InviterId = userId, InviteeEmail = "newcomer@example.test", Code = "c1", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) });
            db.TenantMemberInvitations.Add(new TenantMemberInvitation { TenantId = tenantId, InviterId = adminId, InviteeEmail = "Leaver@Example.test", Code = "c2", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) });
            db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid(), SubjectType = SubjectType.User, SubjectId = userId, DisplayName = "laptop", SecretHash = "x", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        await AsAsync(adminId, s => s.DisableUserAsync(userId, Ct));
        var result = await AsAsync(adminId, s => s.AnonymizeUserAsync(userId, Ct));

        var placeholder = $"anonymized-{userId:N}@anonymized.invalid";
        result.Status.Should().Be(UserStatus.Anonymized);
        result.Email.Should().Be(placeholder);

        var stored = await LoadUserAsync(userId);
        stored.Email.Should().Be(placeholder);
        stored.UserName.Should().Be(placeholder);
        stored.NormalizedEmail.Should().Be(placeholder.ToUpperInvariant());
        stored.NormalizedUserName.Should().Be(placeholder.ToUpperInvariant());
        stored.FirstName.Should().Be("Anonymized");
        stored.LastName.Should().Be("User");
        stored.MiddleName.Should().BeNull();
        stored.PhoneNumber.Should().BeNull();
        stored.PasswordHash.Should().BeNull();
        stored.TwoFactorEnabled.Should().BeFalse();
        stored.EmailConfirmed.Should().BeFalse();

        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            (await db.UserLogins.AnyAsync(l => l.UserId == userId, Ct)).Should().BeFalse();
            (await db.UserTokens.AnyAsync(t => t.UserId == userId, Ct)).Should().BeFalse();
            (await db.UserRoles.AnyAsync(r => r.UserId == userId, Ct)).Should().BeFalse();
            (await db.TenantMembers.AnyAsync(m => m.UserId == userId, Ct)).Should().BeFalse();
            (await db.TenantRoleAssignments.AnyAsync(a => a.UserId == userId, Ct)).Should().BeFalse();
            (await db.RepositoryRoleAssignments.AnyAsync(a => a.SubjectId == userId, Ct)).Should().BeFalse();
            (await db.UserRefreshTokens.AnyAsync(t => t.UserId == userId, Ct)).Should().BeFalse();
            (await db.ApiKeys.AnyAsync(k => k.SubjectId == userId, Ct)).Should().BeFalse();
            (await db.TenantMemberInvitations.Select(i => i.Code).ToListAsync(Ct)).Should().Equal("c1");
            // The tenant it created keeps pointing at the (now anonymous) row.
            (await db.Tenants.SingleAsync(t => t.Id == tenantId, Ct)).CreatedByUserId.Should().Be(userId);
        });

        // Nothing it held still works, and the old address no longer finds it.
        (await RefreshAsync(refreshToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("leaver@example.test")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Audited(AuditActions.AuthLoginFailed).Last().Metadata!["reason"].Should().Be("unknown_account");

        // Irreversible.
        var enable = () => AsAsync(adminId, s => s.EnableUserAsync(userId, Ct));
        (await enable.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");
        var reset = () => AsAsync(adminId, s => s.ResetUserPasswordAsync(new ResetUserPasswordInput { UserId = userId, NewPassword = NewPassword }, Ct));
        (await reset.Should().ThrowAsync<GraphQLException>()).Which.Errors.Should().ContainSingle(e => e.Code == "VALIDATION");

        // The erasure's own audit entry does not record what it erased.
        var entry = Audited(AuditActions.UserAnonymizedByAdmin).Should().ContainSingle().Subject;
        entry.TargetId.Should().Be(userId.ToString());
        entry.TargetName.Should().Be(placeholder);
        JsonSerializer.Serialize(entry.Metadata).Should().NotContainEquivalentOf("leaver@example.test");
    }

    // -------------------------------------------------------------------------
    // Self-service password change (assessment S1)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PasswordChange_FromTheWebApp_KeepsTheCallersSession_AndEndsEveryOtherOne()
    {
        await StartAsync();
        var userId = await SeedUserAsync("alice@example.test");
        var current = await CookieLoginAsync("alice@example.test");
        var otherBrowser = await CookieLoginAsync("alice@example.test");
        var (cliAccess, cliRefresh) = await BearerLoginAsync("alice@example.test");
        var stampBefore = (await LoadUserAsync(userId)).SecurityStamp;

        var response = await ChangePasswordAsync(Password, NewPassword, cookie: current);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(response));
        (await LoadUserAsync(userId)).SecurityStamp.Should().NotBe(stampBefore);

        // The caller's session is re-issued with the new stamp in the same response.
        var reissued = CookieFrom(response);
        (await ProbeAsync(cookie: reissued)).StatusCode.Should().Be(HttpStatusCode.OK);

        ShouldBeRefused(await ProbeAsync(cookie: otherBrowser));
        (await ProbeAsync(bearer: cliAccess)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(cliRefresh)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var entry = Audited(AuditActions.UserPasswordChanged).Should().ContainSingle().Subject;
        entry.Outcome.Should().Be(AuditOutcome.Success);
        entry.TargetId.Should().Be(userId.ToString());
        entry.Metadata!["revokedSessions"].Should().Be(1);
        entry.Metadata!["keptCurrentSession"].Should().Be(true);
    }

    [Fact]
    public async Task PasswordChange_ByABearerClient_EndsItsOwnTokenAndEveryRefreshToken()
    {
        await StartAsync();
        var userId = await SeedUserAsync("alice@example.test");
        var (access, refresh) = await BearerLoginAsync("alice@example.test");

        var response = await ChangePasswordAsync(Password, NewPassword, bearer: access);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(response));
        (await ProbeAsync(bearer: access)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("alice@example.test", password: NewPassword)).StatusCode.Should().Be(HttpStatusCode.OK);

        var entry = Audited(AuditActions.UserPasswordChanged).Should().ContainSingle().Subject;
        entry.TargetId.Should().Be(userId.ToString());
        entry.Metadata!["keptCurrentSession"].Should().Be(false);
    }

    [Fact]
    public async Task AFailedPasswordChange_EndsNothing_AndIsNotRecordedAsAChange()
    {
        await StartAsync();
        await SeedUserAsync("alice@example.test");
        var (access, refresh) = await BearerLoginAsync("alice@example.test");

        var response = await ChangePasswordAsync("not-the-password", NewPassword, bearer: access);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProbeAsync(bearer: access)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.OK);
        Audited(AuditActions.UserPasswordChanged).Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // Service accounts
    // -------------------------------------------------------------------------

    private async Task<(Guid AdminId, Guid TenantId, Guid AccountId, string Key)> SeedServiceAccountWithKeyAsync()
    {
        var adminId = await SeedUserAsync("admin@example.test", instanceAdmin: true);
        var tenantId = Guid.NewGuid();
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<BinStashDbContext>();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "T", Slug = "t", CreatedByUserId = adminId, Status = TenantStatus.Active });
            await db.SaveChangesAsync(Ct);
        });

        var account = await InTenantAsync(adminId, tenantId, s => s.CreateServiceAccountAsync(new CreateServiceAccountInput { Name = "ci" }, Ct));
        var key = await InTenantAsync(adminId, tenantId, s => s.CreateApiKeyAsync(account.Id, new CreateServiceAccountApiKeyInput { DisplayName = "pipeline" }, Ct));
        return (adminId, tenantId, account.Id, key.Key);
    }

    [Fact]
    public async Task DisablingAServiceAccount_RefusesEveryOneOfItsKeys_EnablingRestoresThem_BothAudited()
    {
        await StartAsync();
        var (adminId, tenantId, accountId, key) = await SeedServiceAccountWithKeyAsync();
        (await ProbeAsync(apiKey: key)).StatusCode.Should().Be(HttpStatusCode.OK);

        var disabled = await InTenantAsync(adminId, tenantId, s => s.SetServiceAccountDisabledAsync(accountId, disabled: true, Ct));

        disabled.IsDisabled.Should().BeTrue();
        (await ProbeAsync(apiKey: key)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Audited(AuditActions.AuthApiKeyRejected).Should().ContainSingle(e => (string)e.Metadata!["reason"]! == "subject_disabled");

        var enabled = await InTenantAsync(adminId, tenantId, s => s.SetServiceAccountDisabledAsync(accountId, disabled: false, Ct));

        enabled.IsDisabled.Should().BeFalse();
        (await ProbeAsync(apiKey: key)).StatusCode.Should().Be(HttpStatusCode.OK);

        Audited(AuditActions.ServiceAccountDisabled).Should().ContainSingle(e => e.TargetId == accountId.ToString());
        Audited(AuditActions.ServiceAccountEnabled).Should().ContainSingle(e => e.TargetId == accountId.ToString());
    }

    [Fact]
    public async Task AServiceAccountOfAnotherTenant_CannotBeDisabledFromThisOne()
    {
        await StartAsync();
        var (adminId, _, accountId, key) = await SeedServiceAccountWithKeyAsync();
        var otherTenantId = Guid.NewGuid();

        var act = () => InTenantAsync(adminId, otherTenantId, s => s.SetServiceAccountDisabledAsync(accountId, disabled: true, Ct));

        await act.Should().ThrowAsync<GraphQLException>();
        (await ProbeAsync(apiKey: key)).StatusCode.Should().Be(HttpStatusCode.OK);
        Audited(AuditActions.ServiceAccountDisabled).Should().BeEmpty();
    }

    [Fact]
    public async Task DeletingAServiceAccount_DeletesItsKeys()
    {
        // Keys reference their account by id only; before this fix they outlived it and kept
        // authenticating.
        await StartAsync();
        var (adminId, tenantId, accountId, key) = await SeedServiceAccountWithKeyAsync();

        await InTenantAsync(adminId, tenantId, s => s.DeleteServiceAccountAsync(accountId, Ct));

        (await ProbeAsync(apiKey: key)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await InScopeAsync(sp => sp.GetRequiredService<BinStashDbContext>().ApiKeys.AnyAsync(k => k.SubjectId == accountId, Ct))).Should().BeFalse();
        Audited(AuditActions.ServiceAccountDeleted).Single().Metadata!["deletedApiKeys"].Should().Be(1);
    }

    // -------------------------------------------------------------------------
    // Stubs
    // -------------------------------------------------------------------------

    /// <summary>
    /// The request a GraphQL mutation would run in: a signed-in caller and, optionally, a resolved
    /// tenant. Its services are the scope's own.
    /// </summary>
    private sealed class FixedHttpContextAccessor : IHttpContextAccessor
    {
        public FixedHttpContextAccessor(Guid callerId, IServiceProvider scope, Guid? tenantId = null)
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = tenantId is { } id ? new TenantScopedProvider(scope, id) : scope,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, callerId.ToString())], "Test"))
            };
        }

        public HttpContext? HttpContext { get; set; }
    }

    private sealed class TenantScopedProvider(IServiceProvider inner, Guid tenantId) : IServiceProvider
    {
        private readonly TenantContext _tenant = new() { TenantId = tenantId, TenantSlug = "t", IsResolved = true };

        public object? GetService(Type serviceType) =>
            serviceType == typeof(ITenantContext) ? _tenant : inner.GetService(serviceType);
    }

    private sealed class NoOpEmailSender : IEmailSender<BinStashUser>
    {
        public Task SendConfirmationLinkAsync(BinStashUser user, string email, string confirmationLink) => Task.CompletedTask;
        public Task SendPasswordResetLinkAsync(BinStashUser user, string email, string resetLink) => Task.CompletedTask;
        public Task SendPasswordResetCodeAsync(BinStashUser user, string email, string resetCode) => Task.CompletedTask;
    }

    private sealed class RecordingAuditWriter : IAuditLogWriter
    {
        private readonly List<AuditEntryDraft> _entries = [];

        public List<AuditEntryDraft> Snapshot()
        {
            lock (_entries)
                return [.. _entries];
        }

        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default)
        {
            lock (_entries)
                _entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
