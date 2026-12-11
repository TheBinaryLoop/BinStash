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

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace BinStash.Server.Auth.Sso;

/// <summary>
/// The one-time code that carries a finished browser SSO login back to the CLI.
/// </summary>
/// <remarks>
/// <para>
/// The browser only ever sees this code, never a token: it travels through a redirect to the
/// CLI's loopback listener, and URLs end up in browser history. The code is useless on its own —
/// redeeming it needs the PKCE verifier whose S256 hash the CLI sent when it started the login,
/// which never left the CLI process (RFC 8252 / RFC 7636 pattern).
/// </para>
/// <para>
/// Stateless: the code is a Data Protection payload with a two-minute lifetime, so no table is
/// needed and the key ring is already shared through the database. Single use is enforced by a
/// per-process replay cache; across replicas the residual window is two minutes and still
/// requires the verifier.
/// </para>
/// </remarks>
public sealed partial class SsoCliCodeService(IDataProtectionProvider dataProtection, IMemoryCache cache)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    private readonly ITimeLimitedDataProtector _protector = dataProtection
        .CreateProtector("BinStash.Sso.CliCode.v1")
        .ToTimeLimitedDataProtector();

    /// <summary>A PKCE S256 challenge: 43 base64url characters (a SHA-256 digest).</summary>
    public static bool IsValidChallenge(string? challenge) => challenge is not null && ChallengeRegex().IsMatch(challenge);

    /// <summary>The CLI's opaque state value, echoed back to it on the loopback redirect.</summary>
    public static bool IsValidState(string? state) => state is not null && StateRegex().IsMatch(state);

    /// <summary>Loopback ports outside the privileged range.</summary>
    public static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    /// <summary>
    /// The loopback redirect target. Built here from a validated port only, so the server can
    /// never be talked into redirecting a code anywhere but the user's own machine.
    /// </summary>
    public static string LoopbackRedirect(int port, string code, string state) =>
        $"http://127.0.0.1:{port}/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";

    public string Issue(Guid userId, string codeChallenge)
    {
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var payload = $"{userId:N}|{codeChallenge}|{nonce}";
        return _protector.Protect(payload, DateTimeOffset.UtcNow.Add(CodeLifetime));
    }

    /// <summary>
    /// Returns the user the code was issued for, or null when the code is malformed, expired,
    /// already redeemed, or the verifier does not match its challenge.
    /// </summary>
    public Guid? Redeem(string? code, string? codeVerifier)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(codeVerifier) || codeVerifier.Length is < 43 or > 128)
            return null;

        string payload;
        try
        {
            payload = _protector.Unprotect(code, out _);
        }
        catch (CryptographicException)
        {
            return null;
        }

        var parts = payload.Split('|');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var userId))
            return null;

        var expectedChallenge = parts[1];
        var actualChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedChallenge), Encoding.ASCII.GetBytes(actualChallenge)))
            return null;

        // Single use. Checked after the verifier, so a guess cannot burn someone else's code.
        var replayKey = $"sso-cli-code:{parts[2]}";
        lock (cache)
        {
            if (cache.TryGetValue(replayKey, out _))
                return null;
            cache.Set(replayKey, true, CodeLifetime + TimeSpan.FromMinutes(1));
        }

        return userId;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex ChallengeRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex StateRegex();
}
