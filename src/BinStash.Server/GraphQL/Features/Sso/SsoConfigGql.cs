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

namespace BinStash.Server.GraphQL.Features.Sso;

/// <summary>Single sign-on configuration as the admin UI sees it.</summary>
public sealed class SsoConfigGql
{
    public required bool DisablePasswordLoginForNonAdmins { get; init; }

    /// <summary>
    /// True when the provider wiring saved in configuration differs from what this process
    /// registered at startup. Authentication handlers are fixed for the life of the process, so
    /// such a change only takes effect after the server restarts.
    /// </summary>
    public required bool PendingRestart { get; init; }

    /// <summary>Configuration keys under <c>Auth:Oidc</c> (outside providers) set by appsettings or the environment.</summary>
    public required IReadOnlyList<string> OverriddenKeys { get; init; }

    public required IReadOnlyList<SsoProviderConfigGql> Providers { get; init; }
}

public sealed class SsoProviderConfigGql
{
    public required string Key { get; init; }
    public required bool Enabled { get; init; }
    public string? DisplayName { get; init; }
    public string? Authority { get; init; }
    public string? ClientId { get; init; }

    /// <summary>Masked as <c>****</c> when set; never returned in clear.</summary>
    public string? ClientSecret { get; init; }

    public required string Scopes { get; init; }
    public required bool RequireHttpsMetadata { get; init; }
    public required bool GetClaimsFromUserInfoEndpoint { get; init; }
    public required string EmailClaim { get; init; }
    public required string EmailVerifiedClaim { get; init; }
    public required string GivenNameClaim { get; init; }
    public required string FamilyNameClaim { get; init; }
    public required string NameClaim { get; init; }
    public required bool TrustEmailWithoutVerifiedClaim { get; init; }
    public required bool AutoProvision { get; init; }
    public string? DefaultTenantId { get; init; }
    public string? AllowedEmailDomains { get; init; }

    /// <summary>Offered on the login page right now: enabled, and registered in this process.</summary>
    public required bool Active { get; init; }

    /// <summary>This provider's handler wiring changed since startup.</summary>
    public required bool PendingRestart { get; init; }

    /// <summary>The redirect URI to register at the IdP.</summary>
    public required string CallbackUrl { get; init; }

    /// <summary>
    /// Field names set by appsettings or the environment. Those win over anything saved here,
    /// so the UI shows them read-only rather than accept an edit that would silently not apply.
    /// </summary>
    public required IReadOnlyList<string> OverriddenFields { get; init; }
}

public sealed class SetSsoProviderInput
{
    public required string Key { get; init; }
    public bool? Enabled { get; init; }
    public string? DisplayName { get; init; }
    public string? Authority { get; init; }
    public string? ClientId { get; init; }

    /// <summary>Submit <c>****</c> (the mask) to keep the stored secret, an empty string to clear it.</summary>
    public string? ClientSecret { get; init; }

    public string? Scopes { get; init; }
    public bool? RequireHttpsMetadata { get; init; }
    public bool? GetClaimsFromUserInfoEndpoint { get; init; }
    public string? EmailClaim { get; init; }
    public string? EmailVerifiedClaim { get; init; }
    public string? GivenNameClaim { get; init; }
    public string? FamilyNameClaim { get; init; }
    public string? NameClaim { get; init; }
    public bool? TrustEmailWithoutVerifiedClaim { get; init; }
    public bool? AutoProvision { get; init; }

    /// <summary>Empty string clears it.</summary>
    public string? DefaultTenantId { get; init; }

    /// <summary>Empty string clears it.</summary>
    public string? AllowedEmailDomains { get; init; }
}

public sealed class SetSsoSettingsInput
{
    public bool? DisablePasswordLoginForNonAdmins { get; init; }
}
