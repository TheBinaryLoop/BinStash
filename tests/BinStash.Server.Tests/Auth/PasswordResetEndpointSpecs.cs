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
using System.Text;
using BinStash.Core.Auditing;
using BinStash.Core.Auth.Tokens;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Auth.Tokens;
using BinStash.Server.Configuration;
using BinStash.Server.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Auth;

/// <summary>
/// Self-service password reset (<c>/api/auth/forgotPassword</c>, <c>/api/auth/resetPassword</c>)
/// over the real endpoints, a real <see cref="UserManager{TUser}"/> and Identity's real token
/// providers. Every refusal is tested with a <em>valid</em> reset code: with a bad one the endpoint
/// answers the same generic failure anyway, and the test would prove nothing.
/// </summary>
public sealed class PasswordResetEndpointSpecs : IAsyncDisposable
{
    private const string Password = "Local#Passw0rd!";
    private const string NewPassword = "Brand-New#Passw0rd!";
    private const string ProviderKey = "corp";
    private const string Issuer = "https://idp.example/realms/corp";

    private readonly RecordingEmailSender _mail = new();
    private readonly RecordingAuditWriter _audit = new();
    private OidcSettings _oidc = new() { Providers = { [ProviderKey] = new OidcProviderSettings { Authority = Issuer, ClientId = "binstash" } } };
    private bool _providerRegistered = true;

    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var dbName = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddDataProtection();
        // Same Identity registration and options as Program.cs.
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
            .AddEntityFrameworkStores<BinStashDbContext>();
        builder.Services.AddAuthorization();

        builder.Services.AddSingleton<IEmailSender<BinStashUser>>(_mail);
        builder.Services.AddSingleton<IAuditLogWriter>(_audit);
        builder.Services.AddSingleton<IOptionsMonitor<OidcSettings>>(_ => new StaticMonitor<OidcSettings>(() => _oidc));
        builder.Services.AddSingleton(_ => new OidcRegistrationSnapshot(
            _providerRegistered ? new Dictionary<string, string> { [ProviderKey] = "fp" } : new Dictionary<string, string>(),
            isDevelopment: false));
        builder.Services.Configure<JwtSettings>(j => j.Key = "a-test-signing-key-that-is-long-enough-for-hs256");
        builder.Services.AddSingleton<IPasswordHasher<ApiKey>, PasswordHasher<ApiKey>>();
        builder.Services.AddScoped<ITokenService, TokenService>();

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapIdentityEndpoints();
        await _app.StartAsync(Ct);

        _client = _app.GetTestServer().CreateClient();
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private enum Kind
    {
        /// <summary>A local account with a password.</summary>
        PasswordUser,

        /// <summary>No password, one external login: what SSO just-in-time provisioning creates.</summary>
        SsoOnly,

        /// <summary>A local account with a password that was later linked to an IdP.</summary>
        LinkedPasswordUser
    }

    private Task<Guid> SeedAsync(string email, Kind kind = Kind.PasswordUser, bool instanceAdmin = false) => InScopeAsync(async sp =>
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

        var created = kind == Kind.SsoOnly ? await users.CreateAsync(user) : await users.CreateAsync(user, Password);
        created.Succeeded.Should().BeTrue();

        if (kind != Kind.PasswordUser)
            (await users.AddLoginAsync(user, new UserLoginInfo(Issuer, "sub-" + email, "Corp"))).Succeeded.Should().BeTrue();

        if (instanceAdmin)
        {
            var roles = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            if (!await roles.RoleExistsAsync(ExternalLoginResolver.InstanceAdminRole))
                await roles.CreateAsync(new IdentityRole<Guid>(ExternalLoginResolver.InstanceAdminRole) { Id = Guid.NewGuid() });
            await users.AddToRoleAsync(user, ExternalLoginResolver.InstanceAdminRole);
        }

        return user.Id;
    });

    /// <summary>A valid reset code, generated the way <c>/forgotPassword</c> does, without the mail.</summary>
    private Task<string> ResetCodeAsync(Guid userId) => InScopeAsync(async sp =>
    {
        var users = sp.GetRequiredService<UserManager<BinStashUser>>();
        var user = await users.FindByIdAsync(userId.ToString());
        var token = await users.GeneratePasswordResetTokenAsync(user!);
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
    });

    private Task<(string? PasswordHash, string? SecurityStamp)> CredentialsAsync(Guid userId) => InScopeAsync(async sp =>
    {
        var user = await sp.GetRequiredService<BinStashDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == userId, Ct);
        return (user.PasswordHash, user.SecurityStamp);
    });

    /// <summary>A real bearer session, issued the way <c>/login</c> issues it.</summary>
    private Task<string> IssueRefreshTokenAsync(Guid userId) => InScopeAsync(async sp =>
    {
        var user = await sp.GetRequiredService<UserManager<BinStashUser>>().FindByIdAsync(userId.ToString());
        var (_, refreshToken) = await sp.GetRequiredService<ITokenService>().CreateTokensAsync(user!);
        return refreshToken;
    });

    private Task<HttpResponseMessage> ForgotAsync(string email) =>
        _client.PostAsJsonAsync("/api/auth/forgotPassword", new { email }, Ct);

    private Task<HttpResponseMessage> ResetAsync(string email, string code, string newPassword = NewPassword) =>
        _client.PostAsJsonAsync("/api/auth/resetPassword", new { email, resetCode = code, newPassword }, Ct);

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken }, Ct);

    private void DisablePasswordLoginForNonAdmins() => _oidc.DisablePasswordLoginForNonAdmins = true;

    private static async Task<string> DescribeAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {response.Content.Headers.ContentType} {await response.Content.ReadAsStringAsync()}";

    // -------------------------------------------------------------------------
    // Normal accounts are unaffected; a successful reset ends renewable sessions
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PasswordUser_CanResetThroughTheMailedCode_AndTheResetRevokesItsRefreshTokens()
    {
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");
        var otherId = await SeedAsync("bob@example.test");
        var aliceSession = await IssueRefreshTokenAsync(userId);
        var bobSession = await IssueRefreshTokenAsync(otherId);
        var (_, stampBefore) = await CredentialsAsync(userId);

        (await ForgotAsync("alice@example.test")).StatusCode.Should().Be(HttpStatusCode.OK);
        var code = _mail.ResetCodes.Should().ContainSingle(m => m.Email == "alice@example.test").Subject.Code;

        var reset = await ResetAsync("alice@example.test", code);

        reset.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(reset));
        var (_, stampAfter) = await CredentialsAsync(userId);
        stampAfter.Should().NotBe(stampBefore);
        (await InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<BinStashUser>>();
            return await users.CheckPasswordAsync((await users.FindByIdAsync(userId.ToString()))!, NewPassword);
        })).Should().BeTrue();

        // The session from before the reset can no longer be renewed; someone else's still can.
        (await RefreshAsync(aliceSession)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(bobSession)).StatusCode.Should().Be(HttpStatusCode.OK);

        var completed = _audit.Entries.Single(e => e.Action == AuditActions.UserPasswordResetCompleted);
        completed.Outcome.Should().Be(AuditOutcome.Success);
        completed.Metadata!["revokedSessions"].Should().Be(1);
    }

    [Fact]
    public async Task FailedReset_RevokesNothing()
    {
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");
        var session = await IssueRefreshTokenAsync(userId);

        (await ResetAsync("alice@example.test", "not-a-valid-code")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await RefreshAsync(session)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // -------------------------------------------------------------------------
    // Explicit null fields bind despite `required` and must not surface as 500
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"email":"alice@example.test","resetCode":null,"newPassword":"N3w-Passw0rd!"}""")]
    [InlineData("""{"email":null,"resetCode":"abc","newPassword":"N3w-Passw0rd!"}""")]
    [InlineData("""{"email":"alice@example.test","resetCode":"abc","newPassword":null}""")]
    public async Task ResetPassword_WithANullField_IsAnsweredLikeAnInvalidToken(string body)
    {
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");
        var session = await IssueRefreshTokenAsync(userId);

        var response = await PostJsonAsync("/api/auth/resetPassword", body);
        var garbage = await ResetAsync("alice@example.test", "not-a-valid-code");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await DescribeAsync(response));
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(await garbage.Content.ReadAsStringAsync(Ct));
        (await RefreshAsync(session)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/api/auth/forgotPassword")]
    [InlineData("/api/auth/resendConfirmationEmail")]
    public async Task MailEndpoints_WithANullEmail_AnswerLikeAnUnknownAddress(string path)
    {
        await StartAsync();

        var response = await PostJsonAsync(path, """{"email":null}""");
        var unknown = await _client.PostAsJsonAsync(path, new { email = "nobody@example.test" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(response));
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(await unknown.Content.ReadAsStringAsync(Ct));
        _mail.ResetCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfirmEmail_WithANullCode_IsUnauthorized()
    {
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");

        var response = await PostJsonAsync("/api/auth/confirmEmail", $$"""{"userId":"{{userId}}","code":null}""");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, await DescribeAsync(response));
    }

    private Task<HttpResponseMessage> PostJsonAsync(string path, string json) =>
        _client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    [Fact]
    public async Task LinkedPasswordUser_IsNotSsoOnly_AndCanReset()
    {
        await StartAsync();
        var userId = await SeedAsync("linked@example.test", Kind.LinkedPasswordUser);

        await ForgotAsync("linked@example.test");
        _mail.ResetCodes.Should().ContainSingle(m => m.Email == "linked@example.test");

        var reset = await ResetAsync("linked@example.test", await ResetCodeAsync(userId));
        reset.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(reset));
    }

    // -------------------------------------------------------------------------
    // SSO-only accounts: refused regardless of the switch
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SsoOnlyAccount_GetsNoResetMail_AndTheResponseIsTheSameAsForAnyoneElse()
    {
        await StartAsync();
        await SeedAsync("alice@example.test");
        var ssoId = await SeedAsync("sso@example.test", Kind.SsoOnly);

        var unknown = await ForgotAsync("nobody@example.test");
        var normal = await ForgotAsync("alice@example.test");
        var refused = await ForgotAsync("sso@example.test");

        var expected = await DescribeAsync(unknown);
        (await DescribeAsync(normal)).Should().Be(expected);
        (await DescribeAsync(refused)).Should().Be(expected);
        refused.Headers.Select(h => h.Key).Should().BeEquivalentTo(normal.Headers.Select(h => h.Key));

        _mail.ResetCodes.Select(m => m.Email).Should().Equal("alice@example.test");

        var denied = _audit.Entries.Single(e => e.Action == AuditActions.UserPasswordResetRequested && e.Outcome == AuditOutcome.Denied);
        denied.TargetId.Should().Be(ssoId.ToString());
        denied.Metadata!["reason"].Should().Be("sso_only_account");
    }

    [Fact]
    public async Task SsoOnlyAccount_CannotUseAValidResetCode_AndGetsTheInvalidTokenAnswer()
    {
        await StartAsync();
        var ssoId = await SeedAsync("sso@example.test", Kind.SsoOnly);
        var session = await IssueRefreshTokenAsync(ssoId);
        var validCode = await ResetCodeAsync(ssoId);

        var invalid = await ResetAsync("sso@example.test", "bm90LWEtdmFsaWQtY29kZQ");
        var refused = await ResetAsync("sso@example.test", validCode);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await DescribeAsync(refused)).Should().Be(await DescribeAsync(invalid));

        (await CredentialsAsync(ssoId)).PasswordHash.Should().BeNull();
        (await RefreshAsync(session)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Both attempts — the garbage code and the valid one — are refused for the account itself,
        // before the code is looked at.
        _audit.Entries.Where(e => e.Action == AuditActions.UserPasswordResetCompleted)
            .Should().HaveCount(2).And.OnlyContain(e =>
                e.Outcome == AuditOutcome.Denied && (string)e.Metadata!["reason"]! == "sso_only_account");
    }

    [Fact]
    public async Task SsoOnlyAccount_IsRefused_EvenWhenItIsAnInstanceAdmin()
    {
        // "Regardless of role": an IdP-provisioned account later promoted to instance admin still
        // gets its password from an admin, not from a reset mail.
        await StartAsync();
        var ssoAdminId = await SeedAsync("sso-admin@example.test", Kind.SsoOnly, instanceAdmin: true);

        await ForgotAsync("sso-admin@example.test");
        var reset = await ResetAsync("sso-admin@example.test", await ResetCodeAsync(ssoAdminId));

        _mail.ResetCodes.Should().BeEmpty();
        reset.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CredentialsAsync(ssoAdminId)).PasswordHash.Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // DisablePasswordLoginForNonAdmins: the same predicate as the password-login gate
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WithPasswordLoginDisabled_NonAdmin_GetsNoMail_AndCannotUseAValidCode()
    {
        DisablePasswordLoginForNonAdmins();
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");
        var (hashBefore, _) = await CredentialsAsync(userId);
        var session = await IssueRefreshTokenAsync(userId);

        var unknown = await ForgotAsync("nobody@example.test");
        var refusedForgot = await ForgotAsync("alice@example.test");
        (await DescribeAsync(refusedForgot)).Should().Be(await DescribeAsync(unknown));
        _mail.ResetCodes.Should().BeEmpty();

        var invalid = await ResetAsync("alice@example.test", "bm90LWEtdmFsaWQtY29kZQ");
        var refusedReset = await ResetAsync("alice@example.test", await ResetCodeAsync(userId));
        refusedReset.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await DescribeAsync(refusedReset)).Should().Be(await DescribeAsync(invalid));

        (await CredentialsAsync(userId)).PasswordHash.Should().Be(hashBefore);
        (await RefreshAsync(session)).StatusCode.Should().Be(HttpStatusCode.OK);

        _audit.Entries.Should().Contain(e => e.Action == AuditActions.UserPasswordResetRequested
            && e.Outcome == AuditOutcome.Denied && (string)e.Metadata!["reason"]! == "password_login_disabled");
        _audit.Entries.Should().Contain(e => e.Action == AuditActions.UserPasswordResetCompleted
            && e.Outcome == AuditOutcome.Denied && (string)e.Metadata!["reason"]! == "password_login_disabled");
    }

    [Fact]
    public async Task WithPasswordLoginDisabled_InstanceAdmin_CanStillReset()
    {
        DisablePasswordLoginForNonAdmins();
        await StartAsync();
        var adminId = await SeedAsync("admin@example.test", instanceAdmin: true);

        await ForgotAsync("admin@example.test");
        var code = _mail.ResetCodes.Should().ContainSingle().Subject.Code;
        var reset = await ResetAsync("admin@example.test", code);

        reset.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(reset));
        (await CredentialsAsync(adminId)).PasswordHash.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false, true)]  // provider configured but disabled
    [InlineData(true, false)]  // provider enabled but not registered in this process
    public async Task WithPasswordLoginDisabled_ButNoActiveProvider_TheSwitchIsInert(bool providerEnabled, bool providerRegistered)
    {
        DisablePasswordLoginForNonAdmins();
        _oidc.Providers[ProviderKey].Enabled = providerEnabled;
        _providerRegistered = providerRegistered;
        await StartAsync();
        var userId = await SeedAsync("alice@example.test");

        await ForgotAsync("alice@example.test");
        _mail.ResetCodes.Should().ContainSingle();

        var reset = await ResetAsync("alice@example.test", await ResetCodeAsync(userId));
        reset.StatusCode.Should().Be(HttpStatusCode.OK, await DescribeAsync(reset));
    }

    // -------------------------------------------------------------------------
    // Stubs
    // -------------------------------------------------------------------------

    private sealed class RecordingEmailSender : IEmailSender<BinStashUser>
    {
        public List<(string Email, string Code)> ResetCodes { get; } = [];

        public Task SendConfirmationLinkAsync(BinStashUser user, string email, string confirmationLink) => Task.CompletedTask;

        public Task SendPasswordResetLinkAsync(BinStashUser user, string email, string resetLink) => Task.CompletedTask;

        public Task SendPasswordResetCodeAsync(BinStashUser user, string email, string resetCode)
        {
            ResetCodes.Add((email, resetCode));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAuditWriter : IAuditLogWriter
    {
        public List<AuditEntryDraft> Entries { get; } = [];

        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default)
        {
            lock (Entries)
                Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticMonitor<T>(Func<T> value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value();
        public T Get(string? name) => value();
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
