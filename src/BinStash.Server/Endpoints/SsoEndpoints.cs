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
using BinStash.Core.Auth.Tokens;
using BinStash.Core.Entities;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Configuration;
using BinStash.Server.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Endpoints;

/// <summary>
/// OpenID Connect single sign-on for the web app and the CLI.
/// </summary>
/// <remarks>
/// <para>
/// Flow: <c>/login</c> (or <c>/cli</c>) challenges the provider's handler → the IdP → the
/// handler's callback validates state, nonce and the PKCE-protected code, and parks the IdP
/// principal in Identity's short-lived external cookie → <c>/complete</c> applies the linking
/// rules (<see cref="ExternalLoginResolver"/>) and issues exactly what a password login issues:
/// the Identity application cookie for the web app, or — through a one-time code redeemed with
/// the CLI's PKCE verifier — the BinStash access/refresh token pair.
/// </para>
/// <para>
/// Everything the completion step needs (provider, mode, return URL, CLI loopback parameters)
/// travels in the authentication properties sealed into the correlation and external cookies.
/// Nothing is read back from the completion request's query string.
/// </para>
/// </remarks>
public static class SsoEndpoints
{
    private const string ItemProvider = "binstash.sso.provider";
    private const string ItemMode = "binstash.sso.mode";
    private const string ItemReturnUrl = "binstash.sso.returnUrl";
    private const string ItemCliPort = "binstash.sso.cli.port";
    private const string ItemCliState = "binstash.sso.cli.state";
    private const string ItemCliChallenge = "binstash.sso.cli.challenge";

    private const string ModeWeb = "web";
    private const string ModeCli = "cli";

    private const string CompletePath = "/api/auth/sso/complete";
    private const string DefaultReturnUrl = "/workspaces";

    public static RouteGroupBuilder MapSsoEndpoints(this IEndpointRouteBuilder app)
    {
        var requestLimits = app.ServiceProvider.GetRequiredService<IOptions<RequestLimitSettings>>().Value;

        var group = app.MapGroup("/api/auth/sso")
            .WithTags("Authentication")
            .AllowAnonymous()
            .RequireSmallRequestBody(requestLimits.MaxSmallRequestBodyBytes);

        group.MapGet("/providers", GetProviders)
            .WithDescription("Lists the single sign-on providers offered on the login page. Public: key and display name only.");

        group.MapGet("/{provider}/login", StartWebLogin)
            .RequireRateLimiting(RateLimitPolicies.Authentication);

        group.MapGet("/{provider}/cli", StartCliLogin)
            .RequireRateLimiting(RateLimitPolicies.Authentication);

        // Its own, generous budget rather than the shared Authentication one: it does nothing
        // without the external cookie, which only a completed IdP round trip (already throttled
        // at /login and /cli) produces, and a tight limit here would throw away a login the user
        // has just completed at the IdP. It is still limited, because each call resolves — and
        // may provision — an account.
        group.MapGet("/complete", CompleteAsync)
            .RequireRateLimiting(RateLimitPolicies.SsoCompletion);

        group.MapPost("/cli/token", RedeemCliCodeAsync)
            .RequireRateLimiting(RateLimitPolicies.Authentication);

        return group;
    }

    public sealed record SsoProviderInfo(string Key, string DisplayName);

    public sealed record SsoProvidersResponse(IReadOnlyList<SsoProviderInfo> Providers, bool PasswordLoginDisabledForNonAdmins);

    public sealed record CliTokenRequest(string Code, string CodeVerifier);

    private static IResult GetProviders(IOptionsMonitor<OidcSettings> oidc, OidcRegistrationSnapshot snapshot)
    {
        var settings = oidc.CurrentValue;
        var providers = ActiveProviders(settings, snapshot)
            .Select(p => new SsoProviderInfo(p.Key, p.Value.DisplayName ?? p.Key))
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Results.Ok(new SsoProvidersResponse(providers, settings.DisablePasswordLoginForNonAdmins && providers.Count > 0));
    }

    /// <summary>
    /// Providers that are enabled in the live configuration and have a handler in this process.
    /// A provider added since startup is not offered until the restart that registers it.
    /// </summary>
    internal static IEnumerable<KeyValuePair<string, OidcProviderSettings>> ActiveProviders(OidcSettings settings, OidcRegistrationSnapshot snapshot) =>
        settings.Providers
            .Where(p => OidcSettings.IsValidProviderKey(p.Key) && p.Value.Enabled && snapshot.IsRegistered(p.Key))
            .Select(p => new KeyValuePair<string, OidcProviderSettings>(p.Key.ToLowerInvariant(), p.Value));

    private static OidcProviderSettings? FindActive(string provider, OidcSettings settings, OidcRegistrationSnapshot snapshot) =>
        ActiveProviders(settings, snapshot).FirstOrDefault(p => p.Key == provider.ToLowerInvariant()).Value;

    private static IResult StartWebLogin(string provider, [FromQuery] string? returnUrl, IOptionsMonitor<OidcSettings> oidc, OidcRegistrationSnapshot snapshot)
    {
        if (FindActive(provider, oidc.CurrentValue, snapshot) is null)
            return Results.Redirect("/sign-in?ssoError=unknown_provider");

        var properties = new AuthenticationProperties { RedirectUri = CompletePath };
        properties.Items[ItemProvider] = provider.ToLowerInvariant();
        properties.Items[ItemMode] = ModeWeb;
        properties.Items[ItemReturnUrl] = IsLocalUrl(returnUrl) ? returnUrl : DefaultReturnUrl;

        return Results.Challenge(properties, [OidcSettings.SchemeName(provider)]);
    }

    private static IResult StartCliLogin(
        string provider,
        [FromQuery] int port,
        [FromQuery] string? state,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        IOptionsMonitor<OidcSettings> oidc,
        OidcRegistrationSnapshot snapshot)
    {
        if (!SsoCliCodeService.IsValidPort(port) || !SsoCliCodeService.IsValidState(state) ||
            !SsoCliCodeService.IsValidChallenge(codeChallenge) || !string.Equals(codeChallengeMethod, "S256", StringComparison.Ordinal))
        {
            return Results.Problem("A loopback port, a state value and an S256 PKCE code challenge are required.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (FindActive(provider, oidc.CurrentValue, snapshot) is null)
            return Results.Problem("Unknown or disabled single sign-on provider.", statusCode: StatusCodes.Status404NotFound);

        var properties = new AuthenticationProperties { RedirectUri = CompletePath };
        properties.Items[ItemProvider] = provider.ToLowerInvariant();
        properties.Items[ItemMode] = ModeCli;
        properties.Items[ItemCliPort] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        properties.Items[ItemCliState] = state;
        properties.Items[ItemCliChallenge] = codeChallenge;

        return Results.Challenge(properties, [OidcSettings.SchemeName(provider)]);
    }

    private static async Task<IResult> CompleteAsync(HttpContext context, IServiceProvider sp, IOptionsMonitor<OidcSettings> oidc, OidcRegistrationSnapshot snapshot)
    {
        var external = await context.AuthenticateAsync(IdentityConstants.ExternalScheme);

        // Whatever happens next, the external cookie has served its purpose.
        await context.SignOutAsync(IdentityConstants.ExternalScheme);

        if (!external.Succeeded || external.Properties is null)
            return Results.Redirect("/sign-in?ssoError=expired");

        var items = external.Properties.Items;
        var providerKey = Item(items, ItemProvider);
        var mode = Item(items, ItemMode);

        // The principal must have been produced by the provider the login was started for.
        if (providerKey is null || external.Principal.FindFirst(OidcAuthenticationExtensions.ProviderClaim)?.Value != providerKey)
            return Results.Redirect("/sign-in?ssoError=failed");

        var provider = FindActive(providerKey, oidc.CurrentValue, snapshot);
        if (provider is null)
            return Fail(mode, items, "unknown_provider");

        var identity = ExternalIdentity.FromPrincipal(external.Principal, providerKey, provider);
        if (identity is null)
        {
            await AuditAsync(sp, AuditActions.AuthSsoLoginFailed, AuditOutcome.Failed, null, null,
                new Dictionary<string, object?> { ["provider"] = providerKey, ["reason"] = "missing_subject" });
            return Fail(mode, items, "failed");
        }

        var resolver = sp.GetRequiredService<ExternalLoginResolver>();
        var resolution = await resolver.ResolveAsync(identity, provider, provider.DisplayName ?? providerKey, context.RequestAborted);

        var baseMetadata = new Dictionary<string, object?>
        {
            ["provider"] = providerKey,
            ["issuer"] = identity.Issuer,
            ["subject"] = identity.Subject,
            ["emailVerified"] = identity.EmailVerified,
            ["mode"] = mode
        };

        if (!resolution.Succeeded)
        {
            var reason = FailureCode(resolution.Failure);
            await AuditAsync(sp, AuditActions.AuthSsoLoginFailed,
                resolution.Failure is SsoFailure.LockedOut or SsoFailure.AccountDisabled or SsoFailure.PrivilegedAccount ? AuditOutcome.Denied : AuditOutcome.Failed,
                resolution.User?.Id, resolution.User?.Email ?? identity.Email,
                new Dictionary<string, object?>(baseMetadata) { ["reason"] = reason });
            return Fail(mode, items, reason);
        }

        var user = resolution.User!;

        if (resolution.Outcome == SsoResolutionOutcome.LinkedByVerifiedEmail)
            await AuditAsync(sp, AuditActions.UserExternalLoginLinked, AuditOutcome.Success, user.Id, user.Email, baseMetadata);

        if (resolution.Outcome == SsoResolutionOutcome.Provisioned)
            await AuditAsync(sp, AuditActions.UserSsoProvisioned, AuditOutcome.Success, user.Id, user.Email,
                new Dictionary<string, object?>(baseMetadata) { ["tenantId"] = resolution.JoinedTenantId });

        await AuditAsync(sp, AuditActions.AuthSsoLoginSucceeded, AuditOutcome.Success, user.Id, user.Email,
            new Dictionary<string, object?>(baseMetadata) { ["resolution"] = resolution.Outcome.ToString() });

        if (mode == ModeCli)
        {
            var codes = sp.GetRequiredService<SsoCliCodeService>();
            var code = codes.Issue(user.Id, items[ItemCliChallenge]!);
            return Results.Redirect(SsoCliCodeService.LoopbackRedirect(CliPort(items), code, items[ItemCliState]!));
        }

        // Same cookie, same persistence as the web app's password login (useCookies=true).
        var signInManager = sp.GetRequiredService<SignInManager<BinStashUser>>();
        signInManager.AuthenticationScheme = IdentityConstants.ApplicationScheme;
        await signInManager.SignInAsync(user, isPersistent: true, authenticationMethod: OidcSettings.SchemeName(providerKey));

        var returnUrl = Item(items, ItemReturnUrl);
        return Results.Redirect(IsLocalUrl(returnUrl) ? returnUrl! : DefaultReturnUrl);
    }

    private static async Task<IResult> RedeemCliCodeAsync([FromBody] CliTokenRequest request, IServiceProvider sp)
    {
        var codes = sp.GetRequiredService<SsoCliCodeService>();
        var userId = codes.Redeem(request.Code, request.CodeVerifier);
        if (userId is null)
        {
            await AuditAsync(sp, AuditActions.AuthSsoCliTokenRejected, AuditOutcome.Failed, null, null,
                new Dictionary<string, object?> { ["reason"] = "invalid_code_or_verifier" });
            return Results.Problem("The code is invalid, expired, already used, or does not match the verifier.", statusCode: StatusCodes.Status400BadRequest);
        }

        var userManager = sp.GetRequiredService<UserManager<BinStashUser>>();
        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        var resolver = sp.GetRequiredService<ExternalLoginResolver>();

        // Re-checked: the account may have been disabled or locked in the two minutes since.
        if (user is null || await resolver.CheckCanSignInAsync(user) is not SsoFailure.None)
        {
            await AuditAsync(sp, AuditActions.AuthSsoCliTokenRejected, AuditOutcome.Denied, userId, user?.Email,
                new Dictionary<string, object?> { ["reason"] = "account_not_allowed" });
            return Results.Problem("The account may not sign in.", statusCode: StatusCodes.Status401Unauthorized);
        }

        var tokenService = sp.GetRequiredService<ITokenService>();
        var (accessToken, refreshToken) = await tokenService.CreateTokensAsync(user);

        await AuditAsync(sp, AuditActions.AuthSsoCliTokenIssued, AuditOutcome.Success, user.Id, user.Email);

        // The same response the password login returns to the CLI.
        return Results.Ok(new AccessTokenResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresIn = 15 * 60
        });
    }

    private static IResult Fail(string? mode, IDictionary<string, string?> items, string reason)
    {
        // The CLI is waiting on its loopback listener; tell it, rather than leaving it to time out.
        if (mode == ModeCli && items.TryGetValue(ItemCliState, out var state) && state is not null)
            return Results.Redirect($"http://127.0.0.1:{CliPort(items)}/callback?error={Uri.EscapeDataString(reason)}&state={Uri.EscapeDataString(state)}");

        return Results.Redirect($"/sign-in?ssoError={Uri.EscapeDataString(reason)}");
    }

    private static int CliPort(IDictionary<string, string?> items) =>
        int.TryParse(Item(items, ItemCliPort), out var port) && SsoCliCodeService.IsValidPort(port)
            ? port
            : throw new InvalidOperationException("The SSO login is missing its loopback port.");

    private static string? Item(IDictionary<string, string?> items, string key) =>
        items.TryGetValue(key, out var value) ? value : null;

    internal static string FailureCode(SsoFailure failure) => failure switch
    {
        SsoFailure.MissingEmail => "missing_email",
        SsoFailure.EmailNotVerified => "email_not_verified",
        SsoFailure.EmailDomainNotAllowed => "email_domain_not_allowed",
        SsoFailure.ProvisioningDisabled => "provisioning_disabled",
        SsoFailure.UnconfirmedLocalAccount => "unconfirmed_local_account",
        SsoFailure.PrivilegedAccount => "privileged_account",
        SsoFailure.AccountDisabled => "account_disabled",
        SsoFailure.LockedOut => "locked_out",
        SsoFailure.NotAllowed => "not_allowed",
        _ => "failed"
    };

    /// <summary>
    /// Only same-origin paths. <c>//host</c> and <c>/\host</c> are protocol-relative to a browser
    /// and would make the return URL an open redirect.
    /// </summary>
    internal static bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url) &&
        url[0] == '/' &&
        (url.Length == 1 || (url[1] != '/' && url[1] != '\\')) &&
        !url.Contains("://", StringComparison.Ordinal) &&
        !url.Any(char.IsControl);

    private static async Task AuditAsync(IServiceProvider sp, string action, AuditOutcome outcome, Guid? userId, string? display, IReadOnlyDictionary<string, object?>? metadata = null)
    {
        var audit = sp.GetRequiredService<IAuditLogWriter>();
        await audit.WriteAsync(new AuditEntryDraft
        {
            Action = action,
            InstanceScoped = true,
            Outcome = outcome,
            TargetType = nameof(BinStashUser),
            TargetId = userId?.ToString(),
            TargetName = display,
            Metadata = metadata
        });
    }
}
