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

using BinStash.Core.Auditing;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Configuration;
using BinStash.Server.GraphQL.Auth;
using BinStash.Server.GraphQL.Features.Instance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.GraphQL.Features.Sso;

/// <summary>
/// Reads and edits the <c>Auth:Oidc</c> configuration section for instance admins.
/// </summary>
/// <remarks>
/// <para>
/// Source of truth is the merged configuration: appsettings and environment variables win over
/// the <c>InstanceSettings</c> table, the same precedence every instance setting has. The UI edits
/// only the database layer, so a value pinned in a deployment's environment is reported as
/// overridden and refused here instead of accepted and silently ignored.
/// </para>
/// <para>
/// Writes go to the database configuration provider alone — not through the configuration root,
/// whose setter would also plant the value in every other provider's in-memory view and make it
/// look externally pinned until the next restart.
/// </para>
/// </remarks>
public sealed class SsoConfigService(
    IHttpContextAccessor httpContextAccessor,
    IAuthorizationService authorizationService,
    IConfiguration configuration,
    OidcRegistrationSnapshot snapshot,
    IOptions<DomainSettings> domain,
    BinStashDbContext db,
    IAuditLogWriter audit)
{
    private const string ProvidersPath = OidcSettings.SectionName + ":Providers";
    private const string DisablePasswordPath = OidcSettings.SectionName + ":DisablePasswordLoginForNonAdmins";

    /// <summary>Every per-provider configuration field, by its key under the provider.</summary>
    internal static readonly string[] ProviderFields =
    [
        nameof(OidcProviderSettings.Enabled),
        nameof(OidcProviderSettings.DisplayName),
        nameof(OidcProviderSettings.Authority),
        nameof(OidcProviderSettings.ClientId),
        nameof(OidcProviderSettings.ClientSecret),
        nameof(OidcProviderSettings.Scopes),
        nameof(OidcProviderSettings.RequireHttpsMetadata),
        nameof(OidcProviderSettings.GetClaimsFromUserInfoEndpoint),
        nameof(OidcProviderSettings.EmailClaim),
        nameof(OidcProviderSettings.EmailVerifiedClaim),
        nameof(OidcProviderSettings.GivenNameClaim),
        nameof(OidcProviderSettings.FamilyNameClaim),
        nameof(OidcProviderSettings.NameClaim),
        nameof(OidcProviderSettings.TrustEmailWithoutVerifiedClaim),
        nameof(OidcProviderSettings.AutoProvision),
        nameof(OidcProviderSettings.DefaultTenantId),
        nameof(OidcProviderSettings.AllowedEmailDomains)
    ];

    public async Task<SsoConfigGql> GetConfigAsync()
    {
        await EnsureAdminAsync();
        return BuildConfig();
    }

    public async Task<SsoConfigGql> SetSettingsAsync(SetSsoSettingsInput input)
    {
        await EnsureAdminAsync();

        var updates = new Dictionary<string, string?>();
        if (input.DisablePasswordLoginForNonAdmins is { } disable)
        {
            if (IsOverridden(DisablePasswordPath))
                throw Validation("DisablePasswordLoginForNonAdmins is set by appsettings or the environment and cannot be changed here.");
            updates[DisablePasswordPath] = Bool(disable);
        }

        await ApplyAsync(updates);
        return BuildConfig();
    }

    public async Task<SsoConfigGql> SetProviderAsync(SetSsoProviderInput input, CancellationToken ct)
    {
        await EnsureAdminAsync();

        var key = input.Key?.Trim().ToLowerInvariant();
        if (!OidcSettings.IsValidProviderKey(key))
            throw Validation("The provider key must be 1–32 lowercase letters, digits or hyphens, starting with a letter or digit.");

        var errors = new List<string>();
        var updates = new Dictionary<string, string?>();

        void Set(string field, string? value)
        {
            var path = FieldPath(key!, field);
            if (IsOverridden(path))
                errors.Add($"{field} is set by appsettings or the environment and cannot be changed here.");
            else
                updates[path] = value;
        }

        void SetText(string field, string? value, bool required = false)
        {
            if (value is null)
                return;
            var trimmed = value.Trim();
            if (trimmed.Length == 0 && required)
            {
                errors.Add($"{field} must not be empty.");
                return;
            }
            Set(field, trimmed.Length == 0 ? null : trimmed);
        }

        if (input.Enabled is { } enabled) Set(nameof(OidcProviderSettings.Enabled), Bool(enabled));
        SetText(nameof(OidcProviderSettings.DisplayName), input.DisplayName);

        if (input.Authority is not null)
        {
            if (!Uri.TryCreate(input.Authority.Trim(), UriKind.Absolute, out var authority) ||
                (authority.Scheme != Uri.UriSchemeHttps && authority.Scheme != Uri.UriSchemeHttp))
                errors.Add("Authority must be an absolute http(s) URL — the issuer, e.g. https://login.microsoftonline.com/<tenant>/v2.0.");
            else
                Set(nameof(OidcProviderSettings.Authority), input.Authority.Trim().TrimEnd('/'));
        }

        SetText(nameof(OidcProviderSettings.ClientId), input.ClientId, required: true);

        if (input.ClientSecret is not null && !string.Equals(input.ClientSecret, InstanceQueryService.SecretMask, StringComparison.Ordinal))
            Set(nameof(OidcProviderSettings.ClientSecret), input.ClientSecret.Length == 0 ? null : input.ClientSecret);

        SetText(nameof(OidcProviderSettings.Scopes), input.Scopes);
        if (input.RequireHttpsMetadata is { } https) Set(nameof(OidcProviderSettings.RequireHttpsMetadata), Bool(https));
        if (input.GetClaimsFromUserInfoEndpoint is { } userInfo) Set(nameof(OidcProviderSettings.GetClaimsFromUserInfoEndpoint), Bool(userInfo));

        SetText(nameof(OidcProviderSettings.EmailClaim), input.EmailClaim, required: true);
        SetText(nameof(OidcProviderSettings.EmailVerifiedClaim), input.EmailVerifiedClaim, required: true);
        SetText(nameof(OidcProviderSettings.GivenNameClaim), input.GivenNameClaim, required: true);
        SetText(nameof(OidcProviderSettings.FamilyNameClaim), input.FamilyNameClaim, required: true);
        SetText(nameof(OidcProviderSettings.NameClaim), input.NameClaim, required: true);

        if (input.TrustEmailWithoutVerifiedClaim is { } trust) Set(nameof(OidcProviderSettings.TrustEmailWithoutVerifiedClaim), Bool(trust));
        if (input.AutoProvision is { } provision) Set(nameof(OidcProviderSettings.AutoProvision), Bool(provision));

        if (input.DefaultTenantId is not null)
        {
            var raw = input.DefaultTenantId.Trim();
            if (raw.Length == 0)
                Set(nameof(OidcProviderSettings.DefaultTenantId), null);
            else if (!Guid.TryParse(raw, out var tenantId) || !await db.Tenants.AnyAsync(t => t.Id == tenantId, ct))
                errors.Add("DefaultTenantId must be the id of an existing tenant.");
            else
                Set(nameof(OidcProviderSettings.DefaultTenantId), tenantId.ToString());
        }

        if (input.AllowedEmailDomains is not null)
        {
            var domains = OidcProviderSettings.SplitList(input.AllowedEmailDomains).Select(d => d.TrimStart('@').ToLowerInvariant()).ToList();
            if (domains.Any(d => !d.Contains('.') || d.Contains('@') || Uri.CheckHostName(d) != UriHostNameType.Dns))
                errors.Add("AllowedEmailDomains must be a space- or comma-separated list of domain names.");
            else
                Set(nameof(OidcProviderSettings.AllowedEmailDomains), domains.Count == 0 ? null : string.Join(' ', domains));
        }

        if (errors.Count > 0)
            throw Validation(string.Join(" ", errors));

        // A new provider must arrive complete; one that already exists may be edited field by field.
        var current = Bind().Providers.GetValueOrDefault(key!);
        var authorityAfter = updates.TryGetValue(FieldPath(key!, nameof(OidcProviderSettings.Authority)), out var a) ? a : current?.Authority;
        var clientIdAfter = updates.TryGetValue(FieldPath(key!, nameof(OidcProviderSettings.ClientId)), out var c) ? c : current?.ClientId;
        if (string.IsNullOrWhiteSpace(authorityAfter) || string.IsNullOrWhiteSpace(clientIdAfter))
            throw Validation("A provider needs at least an Authority and a ClientId.");

        await ApplyAsync(updates);
        return BuildConfig();
    }

    public async Task<SsoConfigGql> DeleteProviderAsync(string key)
    {
        await EnsureAdminAsync();

        var normalized = key?.Trim().ToLowerInvariant();
        if (!OidcSettings.IsValidProviderKey(normalized))
            throw Validation("Unknown provider.");

        if (ProviderFields.Any(f => IsOverridden(FieldPath(normalized!, f))))
            throw Validation("This provider is defined in appsettings or the environment and can only be removed there.");

        var updates = ProviderFields.ToDictionary(f => FieldPath(normalized!, f), _ => (string?)null);
        await ApplyAsync(updates);
        return BuildConfig();
    }

    private SsoConfigGql BuildConfig()
    {
        var settings = Bind();
        var baseUrl = !string.IsNullOrWhiteSpace(domain.Value.BaseUrl)
            ? domain.Value.BaseUrl.TrimEnd('/')
            : httpContextAccessor.HttpContext is { } http ? $"{http.Request.Scheme}://{http.Request.Host}" : string.Empty;

        var providers = settings.Providers
            .Where(p => OidcSettings.IsValidProviderKey(p.Key.ToLowerInvariant()))
            .Select(p =>
            {
                var key = p.Key.ToLowerInvariant();
                var s = p.Value;
                return new SsoProviderConfigGql
                {
                    Key = key,
                    Enabled = s.Enabled,
                    DisplayName = s.DisplayName,
                    Authority = s.Authority,
                    ClientId = s.ClientId,
                    ClientSecret = string.IsNullOrEmpty(s.ClientSecret) ? null : InstanceQueryService.SecretMask,
                    Scopes = s.Scopes,
                    RequireHttpsMetadata = s.RequireHttpsMetadata,
                    GetClaimsFromUserInfoEndpoint = s.GetClaimsFromUserInfoEndpoint,
                    EmailClaim = s.EmailClaim,
                    EmailVerifiedClaim = s.EmailVerifiedClaim,
                    GivenNameClaim = s.GivenNameClaim,
                    FamilyNameClaim = s.FamilyNameClaim,
                    NameClaim = s.NameClaim,
                    TrustEmailWithoutVerifiedClaim = s.TrustEmailWithoutVerifiedClaim,
                    AutoProvision = s.AutoProvision,
                    DefaultTenantId = s.DefaultTenantId,
                    AllowedEmailDomains = s.AllowedEmailDomains,
                    Active = s.Enabled && snapshot.IsRegistered(key),
                    PendingRestart = snapshot.IsPendingRestart(key, s),
                    CallbackUrl = baseUrl + OidcSettings.CallbackPath(key),
                    OverriddenFields = ProviderFields.Where(f => IsOverridden(FieldPath(key, f))).ToList()
                };
            })
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToList();

        return new SsoConfigGql
        {
            DisablePasswordLoginForNonAdmins = settings.DisablePasswordLoginForNonAdmins,
            PendingRestart = snapshot.IsAnyPendingRestart(settings),
            OverriddenKeys = IsOverridden(DisablePasswordPath) ? [nameof(OidcSettings.DisablePasswordLoginForNonAdmins)] : [],
            Providers = providers
        };
    }

    private OidcSettings Bind() =>
        configuration.GetSection(OidcSettings.SectionName).Get<OidcSettings>() ?? new OidcSettings();

    private static string FieldPath(string key, string field) => $"{ProvidersPath}:{key}:{field}";

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>True when a configuration source other than the database holds a value for the key.</summary>
    private bool IsOverridden(string path) =>
        configuration is IConfigurationRoot root &&
        root.Providers.Any(p => p is not DbConfigurationProvider && p.TryGet(path, out var value) && value is not null);

    private async Task ApplyAsync(Dictionary<string, string?> updates)
    {
        if (updates.Count == 0)
            return;

        if (configuration is not IConfigurationRoot root || root.Providers.OfType<DbConfigurationProvider>().FirstOrDefault() is not { } dbProvider)
            throw new GraphQLException("Instance settings are not backed by the database in this process.");

        foreach (var (path, value) in updates)
            dbProvider.Set(path, value);

        root.Reload();

        // Keys only: this dictionary carries the client secret.
        await audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.InstanceSsoConfigChanged,
            InstanceScoped = true,
            TargetType = "InstanceSettings",
            Metadata = new Dictionary<string, object?>
            {
                ["changedKeys"] = updates.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray()
            }
        });
    }

    private static GraphQLException Validation(string message) =>
        new(ErrorBuilder.New().SetMessage(message).SetCode("VALIDATION").Build());

    private async Task EnsureAdminAsync()
    {
        var user = httpContextAccessor.HttpContext?.User ?? throw new GraphQLException("No user context.");
        await GraphQlAuth.EnsureInstancePermissionAsync(user, authorizationService, InstancePermission.Admin);
    }
}
