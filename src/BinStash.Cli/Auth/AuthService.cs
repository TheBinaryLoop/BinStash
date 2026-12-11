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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BinStash.Cli.Clients;

namespace BinStash.Cli.Auth;

public class AuthService(HttpClient http)
{
    public async Task<TokenInfo> LoginAsync(string email, string password)
    {
        var now = DateTimeOffset.UtcNow;
        var response = await http.PostAsJsonAsync("auth/login", new LoginRequest(email, password), SourceGenerationContext.Default.LoginRequest);
        // The server's reason (wrong credentials, locked out, password login disabled), not a bare status.
        if (!response.IsSuccessStatusCode)
            throw await BinStashApiException.FromResponseAsync(response);

        var tokenResponse = await response.Content.ReadAsStringAsync();
        var token = JsonSerializer.Deserialize(tokenResponse, SourceGenerationContext.Default.TokenResponse);
        var tokenInfo = new TokenInfo
        {
            AccessToken = token!.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresAt = now.AddSeconds(token.ExpiresIn).UtcDateTime
        };
        await CredentialStore.SaveAsync(http.BaseAddress!, tokenInfo);
        return tokenInfo;
    }

    /// <summary>
    /// The SSO providers the server offers. Anonymous; key and display name only.
    /// </summary>
    public async Task<List<SsoProviderInfo>> GetSsoProvidersAsync(CancellationToken ct = default)
    {
        var response = await http.GetAsync("auth/sso/providers", ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize(json, SourceGenerationContext.Default.SsoProvidersResponse)?.Providers ?? [];
    }

    /// <summary>
    /// Browser-based single sign-on (RFC 8252): the server runs the OpenID Connect login, then
    /// redirects the browser to a loopback listener here with a one-time code. The code is bound
    /// to a PKCE challenge whose verifier never leaves this process, and is exchanged for the same
    /// access/refresh token pair a password login returns.
    /// </summary>
    /// <param name="onBrowserUrl">Receives the URL to open; called before waiting, so it can be printed for headless use.</param>
    public async Task<TokenInfo> LoginWithSsoAsync(string provider, Action<string> onBrowserUrl, TimeSpan timeout, CancellationToken ct = default)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        using var listener = new SsoLoopbackListener();
        var url = new Uri(http.BaseAddress!,
            $"auth/sso/{Uri.EscapeDataString(provider)}/cli?port={listener.Port}&state={state}&code_challenge={challenge}&code_challenge_method=S256");
        onBrowserUrl(url.ToString());

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        IReadOnlyDictionary<string, string> callback;
        try
        {
            callback = await listener.WaitForCallbackAsync(state, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No single sign-on response within {timeout.TotalMinutes:0} minutes.");
        }

        if (callback.TryGetValue("error", out var error))
            throw new InvalidOperationException($"Single sign-on was refused by the server: {error}");

        if (!callback.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            throw new InvalidOperationException("The single sign-on response carried no code.");

        var now = DateTimeOffset.UtcNow;
        var response = await http.PostAsJsonAsync("auth/sso/cli/token", new SsoCliTokenRequest(code, verifier), SourceGenerationContext.Default.SsoCliTokenRequest, ct);
        response.EnsureSuccessStatusCode();

        var tokenResponse = await response.Content.ReadAsStringAsync(ct);
        var token = JsonSerializer.Deserialize(tokenResponse, SourceGenerationContext.Default.TokenResponse);
        var tokenInfo = new TokenInfo
        {
            AccessToken = token!.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresAt = now.AddSeconds(token.ExpiresIn).UtcDateTime
        };
        await CredentialStore.SaveAsync(http.BaseAddress!, tokenInfo);
        return tokenInfo;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Logout()
    {
        CredentialStore.ClearAll();
    }

    /// <summary>
    /// Serialises renewals within the process. A refresh token is single-use: two requests that
    /// both renew with it would leave the second one refused.
    /// </summary>
    private static readonly SemaphoreSlim RenewalLock = new(1, 1);

    public async Task<string> GetValidAccessTokenAsync()
    {
        var token = await CredentialStore.LoadAsync(http.BaseAddress!)
                    ?? throw CliAuthenticationException.NotLoggedIn(http.BaseAddress!);

        if (!token.IsExpired())
            return token.AccessToken;

        await RenewalLock.WaitAsync();
        try
        {
            // Another request may have renewed it while this one waited.
            token = await CredentialStore.LoadAsync(http.BaseAddress!)
                    ?? throw CliAuthenticationException.NotLoggedIn(http.BaseAddress!);
            if (!token.IsExpired())
                return token.AccessToken;

            var refreshed = await RefreshAsync(token.RefreshToken);
            await CredentialStore.SaveAsync(http.BaseAddress!, refreshed);
            return refreshed.AccessToken;
        }
        finally
        {
            RenewalLock.Release();
        }
    }

    /// <summary>
    /// The server refused <paramref name="rejectedAccessToken"/> although it has not expired
    /// locally — the account's session was ended on the server (password change, disable/enable),
    /// or the token predates the server's session binding. Renews it once with the stored refresh
    /// token and returns the new access token. If another request already renewed it, returns that
    /// token without asking the server again.
    /// </summary>
    /// <exception cref="CliAuthenticationException">Not logged in, or the server refused the refresh token too.</exception>
    public async Task<string> RenewAfterRejectionAsync(string rejectedAccessToken, CancellationToken ct = default)
    {
        await RenewalLock.WaitAsync(ct);
        try
        {
            var stored = await CredentialStore.LoadAsync(http.BaseAddress!)
                         ?? throw CliAuthenticationException.NotLoggedIn(http.BaseAddress!);

            if (!string.Equals(stored.AccessToken, rejectedAccessToken, StringComparison.Ordinal))
                return stored.AccessToken;

            var refreshed = await RefreshAsync(stored.RefreshToken, ct);
            await CredentialStore.SaveAsync(http.BaseAddress!, refreshed);
            return refreshed.AccessToken;
        }
        finally
        {
            RenewalLock.Release();
        }
    }

    private async Task<TokenInfo> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        var response = await http.PostAsJsonAsync("auth/refresh", new RefreshRequest(refreshToken), SourceGenerationContext.Default.RefreshRequest, ct);

        // 401: the refresh token is unknown, used, revoked or expired, or the account is disabled
        // or locked out. 400: it is malformed. Either way only a new sign-in helps; anything else
        // (5xx, 429, a network failure) is reported as itself.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            throw CliAuthenticationException.SessionEnded(http.BaseAddress!);

        response.EnsureSuccessStatusCode();

        var tokenResponse = await response.Content.ReadAsStringAsync(ct);
        var token = JsonSerializer.Deserialize(tokenResponse, SourceGenerationContext.Default.TokenResponse);
        return new TokenInfo
        {
            AccessToken = token!.AccessToken,
            RefreshToken = token.RefreshToken,
            ExpiresAt = now.AddSeconds(token.ExpiresIn).UtcDateTime
        };
    }
}

internal record TokenResponse(string AccessToken, string RefreshToken, long ExpiresIn);
internal record LoginRequest(string Email, string Password);
internal record RefreshRequest(string RefreshToken);
internal record SsoCliTokenRequest(string Code, string CodeVerifier);
public record SsoProviderInfo(string Key, string DisplayName);
internal record SsoProvidersResponse(List<SsoProviderInfo> Providers, bool PasswordLoginDisabledForNonAdmins);
