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
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Auth.Repository;
using BinStash.Core.Auth.Tenant;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Instance;
using BinStash.Server.Auth.Repository;
using BinStash.Server.Auth.Tenant;
using BinStash.Server.Configuration;
using BinStash.Server.Context;
using BinStash.Server.Endpoints;
using BinStash.Server.GraphQL.Features.ChunkStores;
using BinStash.Server.GraphQL.Features.Repositories;
using BinStash.Server.GraphQL.Features.Tenants;
using BinStash.Server.Middlewares;
using FluentAssertions;
using HotChocolate;
using Microsoft.AspNetCore.Authentication;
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

namespace BinStash.Server.Tests.Auth;

/// <summary>
/// The CLI's REST surface delegates to the GraphQL services, which refuse by throwing
/// <see cref="GraphQLException"/>. A live test found a service-account key without scopes getting a
/// body-less 500 for <c>GET /api/tenants/{id}/repositories</c>, which the CLI retried for a minute.
/// The refusal must arrive as 403 problem+json, and every other service error as the 4xx it means.
/// </summary>
public sealed class CliApiErrorMappingSpecs : IAsyncDisposable
{
    /// <summary>Same fixed id as the other authorization tests; InstancePermissionHandler caches it process-wide.</summary>
    private static readonly Guid InstanceAdminRoleId = Guid.Parse("0195c0de-0000-7000-8000-00000000a0a0");

    private const string SubjectHeader = "X-Test-Subject";
    private const string ScopesHeader = "X-Test-Scopes";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _serviceAccount = Guid.NewGuid();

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
        builder.Services.AddHttpContextAccessor();
        builder.Services.Configure<TenancySettings>(t => t.Mode = TenancyMode.Multi);
        builder.Services.AddScoped<TenantContext>();
        builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, HeaderSubjectHandler>("Test", _ => { });
        // Same policy names and handlers as Program.cs.
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("Permission:Instance:Admin", p => p.AddRequirements(new InstancePermissionRequirement(InstancePermission.Admin)));
            options.AddPolicy("Permission:Tenant:Admin", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Admin)));
            options.AddPolicy("Permission:Tenant:Member", p => p.AddRequirements(new TenantPermissionRequirement(TenantPermission.Member)));
            options.AddPolicy("Permission:Repo:Admin", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Admin)));
            options.AddPolicy("Permission:Repo:Write", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Write)));
            options.AddPolicy("Permission:Repo:Read", p => p.AddRequirements(new RepositoryPermissionRequirement(RepositoryPermission.Read)));
        });
        builder.Services.AddScoped<IAuthorizationHandler, InstancePermissionHandler>();
        builder.Services.AddScoped<IAuthorizationHandler, TenantPermissionHandler>();
        builder.Services.AddScoped<IAuthorizationHandler, RepositoryPermissionHandler>();

        // The services CliApiEndpoints delegates to; only the query services are constructed here.
        builder.Services.AddScoped<TenantQueryService>();
        builder.Services.AddScoped<RepositoryQueryService>();
        builder.Services.AddScoped<RepositoryMutationService>(_ => throw new NotSupportedException());
        builder.Services.AddScoped<ChunkStoreQueryService>(_ => throw new NotSupportedException());
        builder.Services.AddScoped<ChunkStoreMutationService>(_ => throw new NotSupportedException());

        _app = builder.Build();
        // Same order as Program.cs.
        _app.UseMiddleware<GraphQLErrorProblemMiddleware>();
        _app.UseMiddleware<TenantResolutionMiddleware>();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapCliApiEndpoints();

        // Synthetic routes, one per kind of service error.
        _app.MapGet("/test/throw", IResult (string? code, string message) =>
        {
            var error = ErrorBuilder.New().SetMessage(message);
            if (code is not null)
                error.SetCode(code);
            throw new GraphQLException(error.Build());
        }).RequireAuthorization();

        await _app.StartAsync(Ct);
        _client = _app.GetTestServer().CreateClient();

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
        db.Roles.Add(new IdentityRole<Guid> { Id = InstanceAdminRoleId, Name = "InstanceAdmin", NormalizedName = "INSTANCEADMIN" });
        db.Tenants.Add(new Tenant { Id = _tenant, Name = "One", Slug = "one", Status = TenantStatus.Active });
        db.ServiceAccounts.Add(new ServiceAccount { Id = _serviceAccount, Name = "ci", TenantId = _tenant, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<HttpResponseMessage> GetAsMachineAsync(string path, params string[] scopes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(SubjectHeader, _serviceAccount.ToString());
        request.Headers.Add(ScopesHeader, string.Join(' ', scopes));
        return await _client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    [Fact]
    public async Task Api_key_without_scopes_listing_repositories_gets_403_problem_json()
    {
        await StartAsync();

        var response = await GetAsMachineAsync($"/api/tenants/{_tenant}/repositories");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync(Ct));
        var problem = await ProblemAsync(response);
        problem.GetProperty("status").GetInt32().Should().Be(403);
        problem.GetProperty("code").GetString().Should().Be("FORBIDDEN");
        problem.GetProperty("detail").GetString().Should().Contain("permission");
    }

    [Fact]
    public async Task Api_key_with_a_read_scope_still_lists_repositories()
    {
        await StartAsync();

        var response = await GetAsMachineAsync($"/api/tenants/{_tenant}/repositories", "tenant:member");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("FORBIDDEN", "Forbidden.", 403)]
    [InlineData("UNAUTHORIZED", "Unauthorized.", 403)]
    [InlineData("UNAUTHENTICATED", "No user context.", 403)] // the caller IS authenticated: no 401, which clients answer by renewing
    [InlineData("NOT_FOUND", "Background job 'x' not found.", 404)]
    [InlineData("CONFLICT", "Job is not in a cancellable state.", 409)]
    [InlineData("VALIDATION", "Name is required.", 400)]
    [InlineData("TENANT_CONTEXT_MISSING", "Tenant context is missing.", 400)]
    [InlineData("NOT_IMPLEMENTED", "Deleting tenants is not yet supported.", 501)]
    [InlineData(null, "Repository not found.", 404)]
    [InlineData(null, "Repository name is required.", 400)]
    public async Task Service_errors_map_to_the_status_they_mean(string? code, string message, int expected)
    {
        await StartAsync();

        var query = $"/test/throw?message={Uri.EscapeDataString(message)}" + (code is null ? "" : $"&code={code}");
        var response = await GetAsMachineAsync(query);

        ((int)response.StatusCode).Should().Be(expected);
        var problem = await ProblemAsync(response);
        problem.GetProperty("status").GetInt32().Should().Be(expected);
        if (expected != 403)
            problem.GetProperty("detail").GetString().Should().Be(message);
    }

    [Theory]
    [InlineData("UNAUTHENTICATED", 401)]
    [InlineData(null, 401)]
    public void An_unauthenticated_caller_gets_401(string? code, int expected)
        => GraphQLErrorProblemMiddleware.MapStatus(code, "No user context.", isAuthenticated: false).Should().Be(expected);

    /// <summary>Authenticates as a service account (machine subject) named in a header, with the scopes given.</summary>
    private sealed class HeaderSubjectHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(SubjectHeader, out var subject))
                return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject.ToString()), new("auth_type", "machine") };
            if (Request.Headers.TryGetValue(ScopesHeader, out var scopes))
                claims.AddRange(scopes.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => new Claim("scope", s)));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Test")));
        }
    }
}
