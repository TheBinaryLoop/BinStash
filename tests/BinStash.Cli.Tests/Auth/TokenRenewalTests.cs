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
using BinStash.Cli.Auth;
using BinStash.Cli.Clients;
using BinStash.Cli.Commands;
using BinStash.Cli.Tests.TestSupport;
using CliFx.Infrastructure;
using FluentAssertions;
using Grpc.Core;

namespace BinStash.Cli.Tests.Auth;

/// <summary>
/// Points the CLI's credential store at a directory of its own. The store location is an
/// environment variable, i.e. process-wide, so these tests never run alongside others.
/// </summary>
[CollectionDefinition(nameof(CredentialStoreCollection), DisableParallelization = true)]
public sealed class CredentialStoreCollection;

/// <summary>
/// A stored sign-in whose access token the server refuses before it expires locally — the session
/// was ended on the server (password change, disable/enable) or the token predates the server's
/// session binding. The CLI renews it once and sends the request again.
/// </summary>
[Collection(nameof(CredentialStoreCollection))]
public sealed class TokenRenewalTests : IAsyncDisposable
{
    private const string Slug = "acme";
    private const string RefreshPath = "/api/auth/refresh";
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid RepoId = Guid.NewGuid();

    private readonly FakeBinStashServer _server = new();
    private readonly string _credentialsDir = Path.Combine(Path.GetTempPath(), "binstash-cli-tests", Guid.NewGuid().ToString("N"));
    private readonly string? _previousCredentialsDir = Environment.GetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable);

    public TokenRenewalTests()
    {
        CredentialProtection.UseWhatTheAccountSupports();
        Environment.SetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable, _credentialsDir);

        _server.Json("/api/tenants", $$"""[{"tenantId":"{{TenantId}}","name":"Acme","slug":"{{Slug}}","joinedAt":"2026-01-01T00:00:00Z","role":"Owner"}]""");
        _server.Json($"/api/tenants/{TenantId}/repositories", $$"""[{"id":"{{RepoId}}","name":"app","storageClass":"standard"}]""");
        _server.Json($"/api/tenants/{TenantId}/repositories/{RepoId}/releases", $$"""[{"id":"{{Guid.NewGuid()}}","version":"1.0.0","createdAt":"2026-01-01T00:00:00Z"}]""");
        _server.Json(RefreshPath, """{"accessToken":"new-access","refreshToken":"new-refresh","expiresIn":900}""");

        // The server accepts only the renewed token; the stored one is refused.
        _server.AcceptedBearer = "new-access";
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable, _previousCredentialsDir);
        await _server.DisposeAsync();
        try { Directory.Delete(_credentialsDir, recursive: true); }
        catch (IOException) { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Uri ApiUrl => new(_server.Url + "api/");

    private Task StoreSignInAsync(string accessToken = "old-access", TimeSpan? validFor = null) =>
        CredentialStore.SaveAsync(ApiUrl, new TokenInfo
        {
            AccessToken = accessToken,
            RefreshToken = "old-refresh",
            ExpiresAt = DateTime.UtcNow + (validFor ?? TimeSpan.FromMinutes(10))
        });

    private int RefreshCount => _server.Requests.Count(p => p == RefreshPath);

    private (BinStashApiClient Client, AuthService Auth) StoredSignInClient()
    {
        var auth = new AuthService(new HttpClient { BaseAddress = ApiUrl });
        return (new BinStashApiClient(ApiUrl.ToString(), auth.GetValidAccessTokenAsync, tokenRenewer: auth.RenewAfterRejectionAsync), auth);
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.BuildApplication(console).RunAsync(
            [.. args, "--url", _server.Url, "--tenant", Slug],
            new Dictionary<string, string>());
        return (exitCode, console.ReadOutputString(), console.ReadErrorString());
    }

    [Fact]
    public async Task A_refused_unexpired_token_is_renewed_once_and_the_request_sent_again()
    {
        await StoreSignInAsync();
        var (client, _) = StoredSignInClient();

        var tenants = await client.GetTenantsAsync();

        tenants.Should().ContainSingle().Which.Slug.Should().Be(Slug);
        _server.AuthorizedRequests.Select(r => (r.Path, r.Authorization)).Should().Equal(
            ("/api/tenants", "Bearer old-access"),
            (RefreshPath, null),
            ("/api/tenants", "Bearer new-access"));

        var stored = await CredentialStore.LoadAsync(ApiUrl);
        stored!.AccessToken.Should().Be("new-access");
        stored.RefreshToken.Should().Be("new-refresh", "the rotated refresh token replaces the used one");
    }

    [Fact]
    public async Task A_command_with_a_refused_stored_token_succeeds_after_renewing_it()
    {
        await StoreSignInAsync();

        var (exitCode, output, error) = await RunAsync("release", "list", "-r", "app");

        exitCode.Should().Be(0, error);
        output.Should().Contain("1.0.0");
        RefreshCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)] // refused mid-command, renewal refused
    [InlineData(true)]  // expired locally, renewal refused before the first request
    public async Task A_refused_renewal_tells_the_user_to_sign_in_again(bool expiredLocally)
    {
        _server.Json(RefreshPath, "", status: 401, contentType: "text/plain");
        await StoreSignInAsync(validFor: expiredLocally ? TimeSpan.FromMinutes(-1) : null);

        var (exitCode, _, error) = await RunAsync("release", "list", "-r", "app");

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("session").And.Contain($"auth login --url {_server.Url.TrimEnd('/')}");
        error.Should().NotContain("   at ", "the guidance replaces a stack trace");
        RefreshCount.Should().Be(1);
        _server.Requests.Count(p => p == "/api/tenants").Should().Be(expiredLocally ? 0 : 1, "nothing is sent again without a renewed token");
    }

    [Fact]
    public async Task Concurrent_refusals_renew_once()
    {
        await StoreSignInAsync();
        var (client, _) = StoredSignInClient();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.GetTenantsAsync()));

        results.Should().AllSatisfy(t => t.Should().ContainSingle());
        RefreshCount.Should().Be(1, "a refresh token is single-use; the others take the renewed token from the store");
    }

    [Fact]
    public async Task A_token_refused_again_after_renewal_is_not_renewed_a_second_time()
    {
        _server.AcceptedBearer = "never";
        await StoreSignInAsync();
        var (client, _) = StoredSignInClient();

        var act = () => client.GetTenantsAsync();

        (await act.Should().ThrowAsync<BinStashApiException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        RefreshCount.Should().Be(1);
        _server.Requests.Count(p => p == "/api/tenants").Should().Be(2);
    }

    [Fact]
    public async Task A_streamed_upload_is_not_sent_twice_but_the_session_is_renewed()
    {
        await StoreSignInAsync();
        var auth = new AuthService(new HttpClient { BaseAddress = ApiUrl });
        using var http = new HttpClient(new AuthHeaderHandler(auth.GetValidAccessTokenAsync, "Bearer", auth.RenewAfterRejectionAsync)
        {
            InnerHandler = new SocketsHttpHandler()
        }) { BaseAddress = ApiUrl };

        var act = () => http.PostAsync("upload", new StreamContent(new MemoryStream(new byte[1024])), Ct);

        (await act.Should().ThrowAsync<CliAuthenticationException>()).Which.Message.Should().Contain("run the command again");
        _server.Requests.Count(p => p == "/api/upload").Should().Be(1, "a consumed stream cannot be sent again");
        RefreshCount.Should().Be(1);
        (await CredentialStore.LoadAsync(ApiUrl))!.AccessToken.Should().Be("new-access", "so running the command again works");
    }

    [Theory]
    [InlineData("--token")]
    [InlineData("--api-key")]
    public async Task Explicit_credentials_are_never_renewed(string option)
    {
        await StoreSignInAsync();

        var (exitCode, _, _) = await RunAsync("release", "list", "-r", "app", option, "old-access");

        exitCode.Should().Be(CliExitCodes.Failure);
        RefreshCount.Should().Be(0);
        (await CredentialStore.LoadAsync(ApiUrl))!.AccessToken.Should().Be("old-access", "the stored sign-in is not touched");
    }

    // ---------------------------------------------------------------------------------------
    // gRPC ingest: an Unauthenticated upload is run once more with the renewed token

    [Fact]
    public async Task An_unauthenticated_grpc_upload_is_run_again_with_the_renewed_token()
    {
        var tokens = new List<string>();
        var renewals = 0;

        await BinStashGrpcClient.RunWithRenewalAsync(
            () => Task.FromResult("old-access"), "Bearer",
            (rejected, _) => { renewals++; rejected.Should().Be("old-access"); return Task.FromResult("new-access"); },
            token =>
            {
                tokens.Add(token);
                return token == "old-access"
                    ? throw new RpcException(new Status(StatusCode.Unauthenticated, "session ended"))
                    : Task.CompletedTask;
            },
            Ct);

        tokens.Should().Equal("old-access", "new-access");
        renewals.Should().Be(1);
    }

    [Fact]
    public async Task A_grpc_upload_refused_again_after_renewal_reports_the_refusal()
    {
        var attempts = 0;
        var renewals = 0;

        var act = () => BinStashGrpcClient.RunWithRenewalAsync(
            () => Task.FromResult("old-access"), "Bearer",
            (_, _) => { renewals++; return Task.FromResult("new-access"); },
            _ => { attempts++; throw new RpcException(new Status(StatusCode.Unauthenticated, "no")); },
            Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        attempts.Should().Be(2);
        renewals.Should().Be(1);
    }

    [Theory]
    [InlineData("Bearer", false)] // --token: nothing to renew with
    [InlineData("ApiKey", true)]  // an API key is never a session
    public async Task A_grpc_upload_without_a_renewable_sign_in_is_not_run_again(string scheme, bool withRenewer)
    {
        var attempts = 0;
        Func<string, CancellationToken, Task<string>>? renewer = withRenewer ? (_, _) => Task.FromResult("x") : null;

        var act = () => BinStashGrpcClient.RunWithRenewalAsync(
            () => Task.FromResult("credential"), scheme, renewer,
            _ => { attempts++; throw new RpcException(new Status(StatusCode.Unauthenticated, "no")); },
            Ct);

        await act.Should().ThrowAsync<RpcException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task A_grpc_upload_that_fails_otherwise_is_not_run_again()
    {
        var attempts = 0;

        var act = () => BinStashGrpcClient.RunWithRenewalAsync(
            () => Task.FromResult("old-access"), "Bearer",
            (_, _) => Task.FromResult("new-access"),
            _ => { attempts++; throw new RpcException(new Status(StatusCode.DataLoss, "broken")); },
            Ct);

        await act.Should().ThrowAsync<RpcException>();
        attempts.Should().Be(1);
    }
}
