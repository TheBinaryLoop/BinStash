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
using BinStash.Server.Configuration;

namespace BinStash.Server.Auth.Sso;

/// <summary>
/// The person an IdP vouched for, reduced to what account resolution needs.
/// </summary>
/// <param name="ProviderKey">The configuration key of the provider that produced the identity.</param>
/// <param name="Issuer">The validated ID token's <c>iss</c>. Together with <paramref name="Subject"/> it is the stable identity key.</param>
/// <param name="Subject">The validated ID token's <c>sub</c>.</param>
/// <param name="EmailVerified">True only when the IdP asserted <c>email_verified=true</c>.</param>
public sealed record ExternalIdentity(
    string ProviderKey,
    string Issuer,
    string Subject,
    string? Email,
    bool EmailVerified,
    string? GivenName,
    string? FamilyName,
    string? Name)
{
    /// <summary>
    /// Reads an identity off the external-cookie principal using the provider's claim mappings.
    /// Returns null when the issuer or subject is missing — nothing can be keyed on such a login.
    /// </summary>
    public static ExternalIdentity? FromPrincipal(ClaimsPrincipal principal, string providerKey, OidcProviderSettings provider)
    {
        var issuer = principal.FindFirstValue(OidcAuthenticationExtensions.IssuerClaim);
        var subject = principal.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
            return null;

        var email = Value(principal, provider.EmailClaim);

        return new ExternalIdentity(
            providerKey,
            issuer,
            subject,
            string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            IsTrue(Value(principal, provider.EmailVerifiedClaim)),
            Value(principal, provider.GivenNameClaim),
            Value(principal, provider.FamilyNameClaim),
            Value(principal, provider.NameClaim));
    }

    /// <summary>
    /// Only an explicit true counts. IdPs send this as a JSON boolean, which surfaces as
    /// <c>true</c> or <c>True</c> depending on the path it took; anything else — absent, false,
    /// malformed — is unverified.
    /// </summary>
    internal static bool IsTrue(string? value) =>
        bool.TryParse(value?.Trim(), out var parsed) && parsed;

    private static string? Value(ClaimsPrincipal principal, string? claimType) =>
        string.IsNullOrWhiteSpace(claimType) ? null : principal.FindFirstValue(claimType);
}
