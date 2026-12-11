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
using BinStash.Server.Configuration;

namespace BinStash.Server.Auth.Sso;

/// <summary>
/// What the OpenID Connect handlers were wired with when the process started.
/// </summary>
/// <remarks>
/// Authentication schemes and their options are fixed once the host is built, so a provider
/// added or re-pointed in the admin UI only takes effect after a restart. Comparing the live
/// configuration against this snapshot is how the UI knows to say so, instead of leaving an
/// operator to wonder why a saved change does nothing.
/// </remarks>
public sealed class OidcRegistrationSnapshot(IReadOnlyDictionary<string, string> fingerprints, bool isDevelopment)
{
    /// <summary>Provider keys that have a registered handler in this process.</summary>
    public IReadOnlyCollection<string> RegisteredKeys => fingerprints.Keys.ToList();

    public bool IsRegistered(string key) => fingerprints.ContainsKey(key);

    /// <summary>True when the provider's handler wiring differs from what this process registered.</summary>
    public bool IsPendingRestart(string key, OidcProviderSettings? current)
    {
        var shouldBeRegistered = current is not null && current.IsComplete;
        var isRegistered = fingerprints.TryGetValue(key, out var registered);

        if (shouldBeRegistered != isRegistered)
            return true;

        return isRegistered && !string.Equals(registered, Fingerprint(current!, isDevelopment), StringComparison.Ordinal);
    }

    /// <summary>True when any provider's wiring, or the set of providers, has changed since startup.</summary>
    public bool IsAnyPendingRestart(OidcSettings current)
    {
        var keys = current.Providers.Keys
            .Where(OidcSettings.IsValidProviderKey)
            .Select(k => k.ToLowerInvariant())
            .Union(fingerprints.Keys, StringComparer.OrdinalIgnoreCase);

        return keys.Any(k => IsPendingRestart(k, current.Providers.GetValueOrDefault(k)));
    }

    /// <summary>
    /// Hash of the settings the handler is built from. Hashed so the client secret is compared
    /// without being held anywhere in clear beyond the options themselves.
    /// </summary>
    internal static string Fingerprint(OidcProviderSettings provider, bool isDevelopment)
    {
        var material = string.Join('\n',
            provider.Authority?.Trim() ?? string.Empty,
            provider.ClientId?.Trim() ?? string.Empty,
            provider.ClientSecret ?? string.Empty,
            string.Join(' ', provider.GetScopes()),
            (provider.RequireHttpsMetadata || !isDevelopment).ToString(),
            provider.GetClaimsFromUserInfoEndpoint.ToString(),
            // DisplayName is deliberately absent: the login button reads it live.
            provider.EmailClaim, provider.EmailVerifiedClaim, provider.GivenNameClaim, provider.FamilyNameClaim, provider.NameClaim);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
