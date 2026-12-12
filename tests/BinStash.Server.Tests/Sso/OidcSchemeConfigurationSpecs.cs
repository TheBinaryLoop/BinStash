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
using BinStash.Server.Auth.Sso;
using BinStash.Server.Configuration;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace BinStash.Server.Tests.Sso;

/// <summary>
/// Pins the protocol settings of the registered OpenID Connect handlers: authorization-code flow
/// with PKCE (S256), state and nonce on every challenge, and — most importantly — that the IdP
/// principal lands in the external cookie, never directly in the application session.
/// Uses a static IdP configuration, so no network is involved.
/// </summary>
public sealed class OidcSchemeConfigurationSpecs : IAsyncDisposable
{
    private const string Scheme = "oidc-corp";
    private WebApplication? _app;

    private static OidcSettings Settings(Action<OidcProviderSettings>? configure = null)
    {
        var provider = new OidcProviderSettings
        {
            DisplayName = "Corp",
            Authority = "https://idp.example/realms/corp",
            ClientId = "binstash",
            ClientSecret = "s3cret",
            Scopes = "profile email"
        };
        configure?.Invoke(provider);
        return new OidcSettings { Providers = { ["corp"] = provider } };
    }

    private async Task<HttpClient> StartAsync(OidcSettings settings, bool isDevelopment = false, string? publicBaseUrl = null)
    {
        var builder = WebApplication.CreateBuilder();
        // The default providers include the Windows event log, which a CI account may not be
        // allowed to write to; a failing provider makes the logging call itself throw.
        builder.Logging.ClearProviders();
        builder.Services.Configure<DomainSettings>(d => d.BaseUrl = publicBaseUrl);
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication()
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddBinStashOidc(settings, isDevelopment);

        var idp = new OpenIdConnectConfiguration
        {
            Issuer = "https://idp.example/realms/corp",
            AuthorizationEndpoint = "https://idp.example/realms/corp/protocol/openid-connect/auth",
            TokenEndpoint = "https://idp.example/realms/corp/protocol/openid-connect/token"
        };
        builder.Services.PostConfigure<OpenIdConnectOptions>(Scheme, o =>
        {
            o.Configuration = idp;
            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(idp);
        });

        _app = builder.Build();
        _app.UseAuthentication();
        _app.MapGet("/challenge", () => Results.Challenge(new AuthenticationProperties { RedirectUri = "/done" }, [Scheme]));
        await _app.StartAsync(TestContext.Current.CancellationToken);

        var client = _app.GetTestServer().CreateClient();
        client.BaseAddress = new Uri("https://binstash.example");
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private OpenIdConnectOptions Options() =>
        _app!.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Scheme);

    [Fact]
    public async Task Handler_SignsIntoExternalCookie_NotTheApplicationSession()
    {
        await StartAsync(Settings());

        Options().SignInScheme.Should().Be(IdentityConstants.ExternalScheme);
    }

    [Fact]
    public async Task Handler_UsesCodeFlowWithPkce_AndDoesNotKeepIdpTokens()
    {
        await StartAsync(Settings());
        var options = Options();

        options.ResponseType.Should().Be(OpenIdConnectResponseType.Code);
        options.UsePkce.Should().BeTrue();
        options.ProtocolValidator.RequireNonce.Should().BeTrue();
        options.ProtocolValidator.RequireState.Should().BeTrue();
        options.SaveTokens.Should().BeFalse();
        options.MapInboundClaims.Should().BeFalse();
        options.CallbackPath.Value.Should().Be("/api/auth/sso/corp/callback");
        options.Scope.Should().Contain(["openid", "profile", "email"]);
    }

    [Fact]
    public async Task Challenge_RedirectsToIdpWithStateNonceAndS256Challenge()
    {
        var client = await StartAsync(Settings());

        var response = await client.GetAsync("/challenge", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be("https://idp.example/realms/corp/protocol/openid-connect/auth");

        var query = QueryHelpers.ParseQuery(location.Query);
        query["response_type"].ToString().Should().Be("code");
        // Query is the default response mode of the code flow, so the handler leaves it implicit;
        // form_post would have to be named.
        (query.TryGetValue("response_mode", out var mode) ? mode.ToString() : "query").Should().Be("query");
        query["client_id"].ToString().Should().Be("binstash");
        query["redirect_uri"].ToString().Should().Be("https://binstash.example/api/auth/sso/corp/callback");
        query["code_challenge_method"].ToString().Should().Be("S256");
        query["code_challenge"].ToString().Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        query["state"].ToString().Should().NotBeNullOrEmpty();
        query["nonce"].ToString().Should().NotBeNullOrEmpty();
        query["scope"].ToString().Split(' ').Should().Contain("openid");

        // The correlation (state) and nonce cookies are what make the callback verifiable.
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        cookies.Should().Contain(c => c.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal) && c.Contains("secure") && c.Contains("samesite=lax"));
        cookies.Should().Contain(c => c.StartsWith(".AspNetCore.OpenIdConnect.Nonce.", StringComparison.Ordinal) && c.Contains("secure") && c.Contains("samesite=lax"));
    }

    [Fact]
    public async Task Challenge_BehindAProxy_UsesTheConfiguredPublicOriginForTheRedirectUri()
    {
        var client = await StartAsync(Settings(), publicBaseUrl: "https://binstash.corp.example/");

        var response = await client.GetAsync("/challenge", TestContext.Current.CancellationToken);

        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        query["redirect_uri"].ToString().Should().Be("https://binstash.corp.example/api/auth/sso/corp/callback");
    }

    [Fact]
    public async Task Callback_WithForgedState_IsRejected_WithoutReflectingIdpInput()
    {
        var client = await StartAsync(Settings());

        var response = await client.GetAsync("/api/auth/sso/corp/callback?code=abc&state=forged&error_description=%3Cscript%3E", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/sign-in?ssoError=failed");
    }

    [Fact]
    public async Task Callback_WithIdpAccessDenied_RedirectsToFixedError()
    {
        var client = await StartAsync(Settings());

        // Without a valid state the handler cannot trust the error either; both land on a fixed code.
        var response = await client.GetAsync("/api/auth/sso/corp/callback?error=access_denied&state=forged", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().StartWith("/sign-in?ssoError=");
    }

    [Fact]
    public async Task HttpMetadata_IsOnlyAllowedInDevelopment()
    {
        await StartAsync(Settings(p => p.RequireHttpsMetadata = false), isDevelopment: false);
        Options().RequireHttpsMetadata.Should().BeTrue();
        await _app!.DisposeAsync();

        await StartAsync(Settings(p => p.RequireHttpsMetadata = false), isDevelopment: true);
        Options().RequireHttpsMetadata.Should().BeFalse();
    }

    [Fact]
    public void IncompleteOrInvalidProviders_AreNotRegistered()
    {
        var settings = new OidcSettings
        {
            Providers =
            {
                ["ok"] = new OidcProviderSettings { Authority = "https://idp.example", ClientId = "x" },
                ["no-client"] = new OidcProviderSettings { Authority = "https://idp.example" },
                ["bad key!"] = new OidcProviderSettings { Authority = "https://idp.example", ClientId = "x" }
            }
        };

        var services = new ServiceCollection();
        services.AddAuthentication().AddBinStashOidc(settings, isDevelopment: false);
        var snapshot = services.BuildServiceProvider().GetRequiredService<OidcRegistrationSnapshot>();

        snapshot.RegisteredKeys.Should().BeEquivalentTo(["ok"]);
    }

    [Fact]
    public void Snapshot_ReportsPendingRestart_WhenWiringChanges_ButNotForPolicyFlags()
    {
        var settings = Settings();
        var services = new ServiceCollection();
        services.AddAuthentication().AddBinStashOidc(settings, isDevelopment: false);
        var snapshot = services.BuildServiceProvider().GetRequiredService<OidcRegistrationSnapshot>();

        var provider = settings.Providers["corp"];
        snapshot.IsPendingRestart("corp", provider).Should().BeFalse();

        // Policy flags are read live — no restart.
        provider.AutoProvision = false;
        provider.Enabled = false;
        provider.AllowedEmailDomains = "corp.example";
        snapshot.IsAnyPendingRestart(settings).Should().BeFalse();

        // Handler wiring is fixed at startup.
        provider.ClientSecret = "rotated";
        snapshot.IsPendingRestart("corp", provider).Should().BeTrue();

        // New provider not yet registered.
        settings.Providers["new"] = new OidcProviderSettings { Authority = "https://other.example", ClientId = "y" };
        snapshot.IsPendingRestart("new", settings.Providers["new"]).Should().BeTrue();
    }
}
