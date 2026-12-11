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

using System.Text.RegularExpressions;

namespace BinStash.Server.Configuration;

/// <summary>
/// Single sign-on via OpenID Connect (section <c>Auth:Oidc</c>).
/// </summary>
/// <remarks>
/// Bound from the merged configuration, so a provider can come from appsettings, environment
/// variables, or the <c>InstanceSettings</c> table the admin UI writes to — in that order of
/// precedence, the same as every other instance setting. The handler wiring (authority, client,
/// secret, scopes) is read once at startup because ASP.NET registers authentication schemes once;
/// changing it requires a restart. Everything else (enabled, linking and provisioning policy,
/// claim mappings) is read live on every login.
/// </remarks>
public sealed partial class OidcSettings
{
    public const string SectionName = "Auth:Oidc";

    /// <summary>
    /// When true, and at least one provider is enabled, accounts that are not instance admins can
    /// no longer sign in with a password. Instance admins always can: that is the break-glass path
    /// for an IdP outage or a broken provider configuration.
    /// </summary>
    public bool DisablePasswordLoginForNonAdmins { get; set; }

    /// <summary>Providers keyed by a short, URL-safe identifier (<c>keycloak</c>, <c>entra</c>, …).</summary>
    public Dictionary<string, OidcProviderSettings> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Letters, digits and hyphens. The key is part of the callback URL and is always used
    /// lowercased; configuration keys are case-insensitive, so <c>Keycloak</c> and <c>keycloak</c>
    /// are the same provider.
    /// </summary>
    public static bool IsValidProviderKey(string? key) => key is not null && ProviderKeyRegex().IsMatch(key.ToLowerInvariant());

    /// <summary>The authentication scheme name registered for a provider key.</summary>
    public static string SchemeName(string providerKey) => $"oidc-{providerKey.ToLowerInvariant()}";

    /// <summary>The redirect URI path the IdP must be configured with, relative to the server root.</summary>
    public static string CallbackPath(string providerKey) => $"/api/auth/sso/{providerKey.ToLowerInvariant()}/callback";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex ProviderKeyRegex();
}

public sealed class OidcProviderSettings
{
    /// <summary>Disabled providers are not offered on the login page and refuse to start a login.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Shown on the "Sign in with …" button.</summary>
    public string? DisplayName { get; set; }

    /// <summary>The issuer URL; discovery is read from <c>{Authority}/.well-known/openid-configuration</c>.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>Space- or comma-separated. <c>openid</c> is always requested.</summary>
    public string Scopes { get; set; } = "openid profile email";

    /// <summary>
    /// Plain-HTTP discovery is only ever honoured in the Development environment (a local
    /// Keycloak in <c>start-dev</c> mode); everywhere else HTTPS metadata is enforced.
    /// </summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>Fetch the userinfo endpoint in addition to the ID token. Some IdPs only put email there.</summary>
    public bool GetClaimsFromUserInfoEndpoint { get; set; } = true;

    // ---- claim mappings ---------------------------------------------------------------------

    public string EmailClaim { get; set; } = "email";
    public string EmailVerifiedClaim { get; set; } = "email_verified";
    public string GivenNameClaim { get; set; } = "given_name";
    public string FamilyNameClaim { get; set; } = "family_name";
    public string NameClaim { get; set; } = "name";

    // ---- linking and provisioning policy ----------------------------------------------------

    /// <summary>
    /// RISK — leave off unless the IdP is known to only ever issue addresses it controls.
    /// When true, the email claim is treated as verified even without <c>email_verified=true</c>.
    /// Linking by an unverified address lets anyone who can set that address on an IdP account
    /// take over the matching BinStash account. Entra ID does not send <c>email_verified</c>, and
    /// its <c>email</c> claim is user-editable in some tenant configurations.
    /// </summary>
    public bool TrustEmailWithoutVerifiedClaim { get; set; }

    /// <summary>Create a BinStash account for an IdP identity that matches none (just-in-time provisioning).</summary>
    public bool AutoProvision { get; set; } = true;

    /// <summary>
    /// Tenant new SSO users join as a plain member. Empty means: the instance's default tenant in
    /// single-tenant mode, none in multi-tenant mode.
    /// </summary>
    public string? DefaultTenantId { get; set; }

    /// <summary>
    /// Space- or comma-separated email domains allowed to create or link an account. Empty means
    /// any. An identity that is already linked is not affected.
    /// </summary>
    public string? AllowedEmailDomains { get; set; }

    public IReadOnlyList<string> GetScopes() => SplitList(Scopes);

    public IReadOnlyList<string> GetAllowedEmailDomains() => SplitList(AllowedEmailDomains)
        .Select(d => d.TrimStart('@').ToLowerInvariant())
        .ToList();

    internal static IReadOnlyList<string> SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    /// <summary>True when the provider carries enough to register a handler.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(ClientId);
}
