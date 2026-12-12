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
using BinStash.Server.Endpoints;
using BinStash.Server.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BinStash.Server.Tests.Sso;

/// <summary>
/// <c>/api/auth/sso/complete</c> carries its own rate-limit policy. Run through the real
/// <see cref="RateLimitingExtensions.AddBinStashRateLimiting"/> and rate-limiter middleware, not
/// just the endpoint metadata: metadata naming a policy that is never registered passes a
/// metadata check and fails every SSO completion at runtime.
/// </summary>
public sealed class SsoCompletionRateLimitSpecs : IAsyncDisposable
{
    private const string CompletePath = "/api/auth/sso/complete";

    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private async Task<HttpClient> StartAsync(int ssoCompletionLimit, int authenticationLimit)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Enabled"] = "true",
            ["RateLimiting:SsoCompletion:PermitLimit"] = ssoCompletionLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RateLimiting:SsoCompletion:Window"] = "00:10:00",
            ["RateLimiting:Authentication:PermitLimit"] = authenticationLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RateLimiting:Authentication:Window"] = "00:10:00"
        });

        builder.Services.AddBinStashRateLimiting(builder.Configuration);
        builder.Services.AddAuthentication().AddCookie(IdentityConstants.ExternalScheme);
        builder.Services.Configure<OidcSettings>(_ => { });
        builder.Services.AddSingleton(new OidcRegistrationSnapshot(new Dictionary<string, string>(), isDevelopment: false));

        _app = builder.Build();
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.MapSsoEndpoints();
        await _app.StartAsync(TestContext.Current.CancellationToken);

        return _app.GetTestServer().CreateClient();
    }

    [Fact]
    public async Task CompleteEndpoint_NamesTheSsoCompletionPolicy()
    {
        await StartAsync(ssoCompletionLimit: 60, authenticationLimit: 10);

        var endpoint = _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == CompletePath);

        endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName.Should().Be(RateLimitPolicies.SsoCompletion);
    }

    [Fact]
    public async Task CompleteEndpoint_IsThrottledOnceItsOwnBudgetIsSpent()
    {
        var client = await StartAsync(ssoCompletionLimit: 1, authenticationLimit: 100);
        var ct = TestContext.Current.CancellationToken;

        var first = await client.GetAsync(CompletePath, ct);
        var second = await client.GetAsync(CompletePath, ct);

        // Without an external cookie the endpoint sends the browser back to the sign-in page.
        first.StatusCode.Should().Be(HttpStatusCode.Redirect);
        first.Headers.Location!.OriginalString.Should().Be("/sign-in?ssoError=expired");
        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task CompleteEndpoint_DoesNotSpendTheSharedAuthenticationBudget()
    {
        var client = await StartAsync(ssoCompletionLimit: 5, authenticationLimit: 1);
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < 3; i++)
            (await client.GetAsync(CompletePath, ct)).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }
}
