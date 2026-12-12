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

using System.Diagnostics;
using System.Text.Json;
using BinStash.Cli.Auth;
using BinStash.Cli.Commands;
using BinStash.Cli.Tests.TestSupport;
using CliFx.Infrastructure;
using FluentAssertions;

namespace BinStash.Cli.Tests.Auth;

/// <summary>
/// <c>auth login</c> for scripts and CI (no terminal to prompt on), <c>auth list</c> not printing
/// usable tokens, and a refusal (403) reported once and clearly instead of being retried.
/// </summary>
/// <remarks>
/// <see cref="FakeInMemoryConsole"/> reports its input as redirected, which is what a CI job's
/// console looks like; the interactive prompts are therefore never reached here.
/// </remarks>
[Collection(nameof(CredentialStoreCollection))]
public sealed class AuthCommandTests : IAsyncDisposable
{
    private const string LoginPath = "/api/auth/login";
    private const string Email = "ci@example.test";
    private const string Password = "S3cret pass#word";

    private readonly FakeBinStashServer _server = new();
    private readonly string _credentialsDir = Path.Combine(Path.GetTempPath(), "binstash-cli-tests", Guid.NewGuid().ToString("N"));
    private readonly string? _previousCredentialsDir = Environment.GetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable);
    private readonly string? _previousPassword = Environment.GetEnvironmentVariable(AuthLoginCommand.PasswordVariable);

    public AuthCommandTests()
    {
        CredentialProtection.UseWhatTheAccountSupports();
        Environment.SetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable, _credentialsDir);
        Environment.SetEnvironmentVariable(AuthLoginCommand.PasswordVariable, null);
        _server.Json(LoginPath, """{"accessToken":"eyJhbGciOiJIUzI1NiJ9.access-token-body.signature","refreshToken":"refresh-token-0123456789abcdef","expiresIn":900}""");
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(CredentialStore.DirectoryOverrideVariable, _previousCredentialsDir);
        Environment.SetEnvironmentVariable(AuthLoginCommand.PasswordVariable, _previousPassword);
        await _server.DisposeAsync();
        try { Directory.Delete(_credentialsDir, recursive: true); }
        catch (IOException) { /* temp dir */ }
    }

    private Uri ApiUrl => new(_server.Url + "api/");

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string[] args, string? input = null)
    {
        using var console = new FakeInMemoryConsole();
        if (input is not null)
            console.WriteInput(input);
        var exitCode = await Program.BuildApplication(console).RunAsync(args, new Dictionary<string, string>());
        return (exitCode, console.ReadOutputString(), console.ReadErrorString());
    }

    private Task<(int ExitCode, string Output, string Error)> LoginAsync(string? input, params string[] args)
        => RunAsync(["auth", "login", "--url", _server.Url, .. args], input);

    private (string Email, string Password)? SentCredentials()
    {
        var sent = _server.RequestBodies.Where(r => r.Path == LoginPath).Select(r => r.Body).LastOrDefault();
        if (sent is null)
            return null;
        using var json = JsonDocument.Parse(sent);
        return (json.RootElement.GetProperty("email").GetString()!, json.RootElement.GetProperty("password").GetString()!);
    }

    // ---------------------------------------------------------------------------------------
    // Non-interactive login

    [Theory]
    [InlineData(Password + "\n")]
    [InlineData(Password + "\r\n")]
    [InlineData(Password)]
    public async Task Login_with_password_on_stdin_signs_in_without_prompting(string stdin)
    {
        var (exitCode, output, error) = await LoginAsync(stdin, "--username", Email, "--password-stdin");

        exitCode.Should().Be(0, error);
        output.Should().Contain("Login successful");
        SentCredentials().Should().Be((Email, Password), "only the trailing line break is stripped");
        (await CredentialStore.LoadAsync(ApiUrl))!.AccessToken.Should().StartWith("eyJhbGci");
    }

    [Fact]
    public async Task Login_with_password_from_the_environment_signs_in_without_prompting()
    {
        Environment.SetEnvironmentVariable(AuthLoginCommand.PasswordVariable, Password);

        var (exitCode, _, error) = await LoginAsync(null, "--username", Email);

        exitCode.Should().Be(0, error);
        SentCredentials().Should().Be((Email, Password));
    }

    [Fact]
    public async Task Login_under_an_account_without_DPAPI_explains_the_failure_and_points_to_api_keys()
    {
        // Only meaningful where DPAPI is refused, e.g. a CI service account without a loaded
        // user profile: there it checks what such a user is told instead of "Access is denied".
        Assert.SkipWhen(!OperatingSystem.IsWindows() || CredentialProtection.DpapiUsable,
            "DPAPI works for this account");
        CredentialStore.UsePortableEncryption = false;
        try
        {
            var (exitCode, _, error) = await LoginAsync(Password, "--username", Email, "--password-stdin");

            exitCode.Should().Be(CliExitCodes.Failure);
            error.Should().Contain("could not be stored").And.Contain("--api-key");
        }
        finally
        {
            CredentialProtection.UseWhatTheAccountSupports();
        }
    }

    [Fact]
    public async Task Login_without_a_terminal_and_without_credentials_fails_fast_with_guidance()
    {
        var (exitCode, _, error) = await LoginAsync(null);

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("no interactive terminal").And.Contain("--password-stdin").And.Contain("BINSTASH_PASSWORD");
        error.Should().NotContain("Failed to read input");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_with_a_username_but_no_password_source_fails_without_sending_anything()
    {
        var (exitCode, _, error) = await LoginAsync(null, "--username", Email);

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("No password");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Password_stdin_needs_a_username()
    {
        var (exitCode, _, error) = await LoginAsync(Password, "--password-stdin");

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("--username");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task There_is_no_password_option()
    {
        var (exitCode, _, _) = await LoginAsync(null, "--username", Email, "--password", Password);

        exitCode.Should().NotBe(0);
        _server.Requests.Should().BeEmpty("a password on the command line is refused, not used");
    }

    [Fact]
    public async Task A_refused_login_exits_non_zero_with_the_servers_reason()
    {
        _server.Json(LoginPath, """{"title":"Unauthorized","status":401,"detail":"Failed"}""", status: 401, contentType: "application/problem+json");

        var (exitCode, _, error) = await LoginAsync(Password, "--username", Email, "--password-stdin");

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("Login failed").And.Contain("401");
        (await CredentialStore.LoadAsync(ApiUrl)).Should().BeNull();
    }

    [Fact]
    public async Task Sso_without_a_browser_or_terminal_fails_fast_instead_of_waiting()
    {
        var watch = Stopwatch.StartNew();

        var (exitCode, _, error) = await LoginAsync(null, "--sso", "--no-browser");

        watch.Stop();
        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("Single sign-on needs a browser").And.Contain("--password-stdin");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "nothing waits for a sign-in that cannot happen");
        _server.Requests.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------------------
    // auth list

    [Fact]
    public async Task List_masks_the_tokens_by_default()
    {
        await CredentialStore.SaveAsync(ApiUrl, new TokenInfo
        {
            AccessToken = "eyJhbGciOiJIUzI1NiJ9.secret-payload.secret-signature",
            RefreshToken = "refresh-SECRET-0123456789abcdef",
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        });

        var (exitCode, output, error) = await RunAsync(["auth", "list"]);

        exitCode.Should().Be(0, error);
        output.Should().Contain(_server.Url.TrimEnd('/'));
        output.Should().Contain("eyJhbGci…").And.Contain("refresh-…");
        output.Should().NotContain("secret-payload").And.NotContain("SECRET-0123456789abcdef");
        output.Should().Contain("--show-secrets");
    }

    [Fact]
    public async Task List_prints_the_full_tokens_only_when_asked()
    {
        await CredentialStore.SaveAsync(ApiUrl, new TokenInfo
        {
            AccessToken = "eyJhbGciOiJIUzI1NiJ9.secret-payload.secret-signature",
            RefreshToken = "refresh-SECRET-0123456789abcdef",
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        });

        var (exitCode, output, _) = await RunAsync(["auth", "list", "--show-secrets"]);

        exitCode.Should().Be(0);
        output.Should().Contain("eyJhbGciOiJIUzI1NiJ9.secret-payload.secret-signature").And.Contain("refresh-SECRET-0123456789abcdef");
    }

    [Theory]
    [InlineData(null, "(none)")]
    [InlineData("short", "*** (5 chars)")]
    [InlineData("0123456789abcdefXYZ", "01234567… (19 chars)")]
    public void Mask_never_shows_more_than_a_short_prefix(string? token, string expected)
        => AuthListCommand.Mask(token).Should().Be(expected);

    // ---------------------------------------------------------------------------------------
    // A refusal is reported once, not retried

    [Fact]
    public async Task A_403_is_not_retried_and_is_reported_as_missing_permission()
    {
        var tenantId = Guid.NewGuid();
        _server.Json("/api/tenants", $$"""[{"tenantId":"{{tenantId}}","name":"Acme","slug":"acme","joinedAt":"2026-01-01T00:00:00Z","role":""}]""");
        _server.Json($"/api/tenants/{tenantId}/repositories",
            """{"title":"Forbidden","status":403,"detail":"The caller is authenticated but lacks the permission this operation requires.","code":"FORBIDDEN"}""",
            status: 403, contentType: "application/problem+json");
        var watch = Stopwatch.StartNew();

        var (exitCode, _, error) = await RunAsync(["repo", "list", "--url", _server.Url, "--tenant", "acme", "--api-key", "id.secret"]);

        watch.Stop();
        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("403").And.Contain("not allowed").And.Contain("scopes");
        _server.Requests.Count(p => p == $"/api/tenants/{tenantId}/repositories").Should().Be(1, "a refusal is final");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "no back-off in front of the answer");
    }
}
