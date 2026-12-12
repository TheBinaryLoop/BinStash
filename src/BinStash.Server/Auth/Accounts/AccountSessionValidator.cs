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
using System.Security.Cryptography;
using System.Text;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Auth.Accounts;

/// <summary>
/// Re-checks, on every authenticated request, that the session still belongs to an active account
/// whose security stamp has not changed since the session was issued.
/// </summary>
/// <remarks>
/// <para>
/// This is what makes offboarding and a password change take effect at once instead of when the
/// credential expires. A JWT access token lives 15 minutes and Identity re-validates its cookie
/// only every 30 minutes by default, so without this a disabled user would keep working for that
/// long. The check is one primary-key lookup of two columns.
/// </para>
/// <para>
/// Disabling an account, an admin or self-service password reset and a password change all rotate
/// the security stamp; any of them therefore ends every cookie session and access token issued
/// before it. <see cref="UserStatus"/> is checked as well, so an account disabled straight in the
/// database is shut out too.
/// </para>
/// <para>
/// Lockout is deliberately not checked here. A lockout is what five wrong passwords produce, and
/// anyone who knows the address can produce it; honouring it per request would let a stranger end
/// the owner's live sessions. Lockout is honoured where a credential is presented: password
/// sign-in, SSO and <c>/api/auth/refresh</c>.
/// </para>
/// </remarks>
public static class AccountSessionValidator
{
    /// <summary>
    /// The JWT claim binding an access token to the account's security stamp at issue time.
    /// </summary>
    /// <remarks>
    /// It carries a hash, never the stamp: a JWT is readable by whoever holds it, and the raw
    /// stamp is the key of Identity's email and phone code providers.
    /// </remarks>
    public const string SecurityStampClaimType = "sst";

    public static string HashSecurityStamp(string? securityStamp) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes("BinStash.Jwt.SecurityStamp.v1|" + (securityStamp ?? string.Empty))));

    /// <summary>
    /// <see cref="JwtBearerEvents.OnTokenValidated"/>: refuses a validly signed access token whose
    /// account is gone, not active, or has a different security stamp than the token was issued for.
    /// </summary>
    /// <remarks>
    /// A token without the stamp claim is refused as well. Only tokens minted before this check
    /// existed lack it, and they are at most 15 minutes old; the client renews through
    /// <c>/refresh</c>.
    /// </remarks>
    public static async Task ValidateBearerAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var stampHash = principal?.FindFirstValue(SecurityStampClaimType);
        if (!TryGetUserId(principal, out var userId) || string.IsNullOrEmpty(stampHash))
        {
            context.Fail("The access token is not bound to an account session.");
            return;
        }

        var account = await LoadAsync(context.HttpContext, userId);
        if (account is null || account.Status != UserStatus.Active || !FixedTimeEquals(HashSecurityStamp(account.SecurityStamp), stampHash))
            context.Fail("The account's session is no longer valid.");
    }

    /// <summary>
    /// <see cref="CookieAuthenticationEvents.OnValidatePrincipal"/> for Identity's application
    /// cookie, run after Identity's own (interval-based) security-stamp validator.
    /// </summary>
    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        // Identity's validator already rejected it.
        if (context.Principal is not { } principal)
            return;

        var stampClaimType = context.HttpContext.RequestServices.GetRequiredService<IOptions<IdentityOptions>>().Value.ClaimsIdentity.SecurityStampClaimType;
        var stamp = principal.FindFirstValue(stampClaimType);

        if (TryGetUserId(principal, out var userId) && !string.IsNullOrEmpty(stamp))
        {
            var account = await LoadAsync(context.HttpContext, userId);
            if (account is not null && account.Status == UserStatus.Active && FixedTimeEquals(account.SecurityStamp ?? string.Empty, stamp))
                return;
        }

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(context.Scheme.Name);
    }

    private static bool TryGetUserId(ClaimsPrincipal? principal, out Guid userId)
    {
        userId = Guid.Empty;
        return principal?.FindFirstValue(ClaimTypes.NameIdentifier) is { } raw && Guid.TryParse(raw, out userId);
    }

    private static Task<AccountState?> LoadAsync(HttpContext http, Guid userId) =>
        http.RequestServices.GetRequiredService<BinStashDbContext>().Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new AccountState(u.Status, u.SecurityStamp))
            .SingleOrDefaultAsync(http.RequestAborted);

    private static bool FixedTimeEquals(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private sealed record AccountState(UserStatus Status, string? SecurityStamp);
}
