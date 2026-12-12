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

using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace BinStash.Server.Configuration;

public sealed class JwtSettings
{
    /// <summary>
    /// The known-insecure development fallback key.  Present here so that the
    /// validator and any logging can reference the same constant rather than
    /// duplicating the string literal across files.
    /// </summary>
    public const string DevFallbackKey = "dev-only-change-me";

    /// <summary>
    /// JWT signing key.  Must be set to a strong random value in all
    /// non-Development environments.  Defaults to the publicly known dev
    /// fallback so the application can start without any explicit configuration
    /// in local development; the validator will emit a warning in that case.
    /// </summary>
    public string Key { get; set; } = DevFallbackKey;

    /// <summary>The issuer used when <see cref="Issuer"/> is not configured.</summary>
    public const string DefaultIssuer = "binstash";

    private string? _issuer;

    /// <summary>
    /// The issuer claim embedded in every JWT and validated on inbound tokens. Optional:
    /// unset or blank means <see cref="DefaultIssuer"/>. Set it to tell apart tokens of separate
    /// BinStash deployments that (wrongly) share a signing key.
    /// </summary>
    /// <remarks>
    /// Issuing and validating both read this one value, so they always agree. Before the default,
    /// an unset issuer issued tokens without an <c>iss</c> claim that validation (which requires
    /// one) then rejected: logins succeeded and every bearer request was a silent 401.
    /// </remarks>
    public string Issuer
    {
        get => string.IsNullOrWhiteSpace(_issuer) ? DefaultIssuer : _issuer;
        set => _issuer = value;
    }

    /// <summary>
    /// True when <see cref="Key"/> was not explicitly configured and the
    /// default dev fallback is in use.  Populated by <see cref="JwtSettingsValidator"/>
    /// at startup validation time; not bound from configuration.
    /// </summary>
    public bool IsUsingDevFallback => string.IsNullOrWhiteSpace(Key) || Key == DevFallbackKey;

    /// <summary>
    /// How inbound bearer tokens are validated: against the same key and <see cref="Issuer"/> that
    /// <c>TokenService</c> signs them with.
    /// </summary>
    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = Issuer,
        ValidateAudience = false,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1)
    };
}
