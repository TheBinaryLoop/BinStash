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
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace BinStash.Server.Auth.Sso;

public static class OidcAuthenticationExtensions
{
    /// <summary>
    /// Claim added to the external principal carrying the issuer of the validated ID token. The
    /// default claim actions strip <c>iss</c>, and the issuer — not the configuration key — is what
    /// an external login is keyed on.
    /// </summary>
    public const string IssuerClaim = "binstash:iss";

    /// <summary>Claim added to the external principal naming the provider key that produced it.</summary>
    public const string ProviderClaim = "binstash:provider";

    /// <summary>
    /// Registers one OpenID Connect handler per complete provider in <paramref name="settings"/>
    /// and records what was registered, so the admin UI can tell when a restart is pending.
    /// </summary>
    public static AuthenticationBuilder AddBinStashOidc(this AuthenticationBuilder builder, OidcSettings settings, bool isDevelopment)
    {
        var registered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawKey, provider) in settings.Providers)
        {
            if (!OidcSettings.IsValidProviderKey(rawKey) || !provider.IsComplete)
                continue;

            var key = rawKey.ToLowerInvariant();
            registered[key] = OidcRegistrationSnapshot.Fingerprint(provider, isDevelopment);
            builder.AddOpenIdConnect(OidcSettings.SchemeName(key), provider.DisplayName ?? key,
                options => ConfigureOptions(options, key, provider, isDevelopment));
        }

        builder.Services.AddSingleton(new OidcRegistrationSnapshot(registered, isDevelopment));
        return builder;
    }

    internal static void ConfigureOptions(OpenIdConnectOptions options, string key, OidcProviderSettings provider, bool isDevelopment)
    {
        // The handler must never sign the raw IdP principal into the application cookie: the
        // instance-wide default scheme forwards to it, and that would bypass every linking rule.
        // The external cookie is a five-minute holding area the completion endpoint reads from.
        options.SignInScheme = IdentityConstants.ExternalScheme;

        options.Authority = provider.Authority;
        options.ClientId = provider.ClientId;
        options.ClientSecret = string.IsNullOrEmpty(provider.ClientSecret) ? null : provider.ClientSecret;
        options.CallbackPath = OidcSettings.CallbackPath(key);

        // Authorization-code flow with PKCE. State (with its correlation cookie) and nonce are
        // generated and validated by the handler on every login.
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.ProtocolValidator.RequireNonce = true;
        options.ProtocolValidator.RequireState = true;

        // A plain 302 back with the code in the query string — no cross-site form POST, so the
        // correlation and nonce cookies can be SameSite=Lax instead of None.
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.NonceCookie.SameSite = SameSiteMode.Lax;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;

        options.RequireHttpsMetadata = provider.RequireHttpsMetadata || !isDevelopment;
        options.GetClaimsFromUserInfoEndpoint = provider.GetClaimsFromUserInfoEndpoint;

        // IdP tokens are only used to identify the person; BinStash issues its own session or JWT.
        options.SaveTokens = false;
        options.MapInboundClaims = false;

        options.Scope.Clear();
        options.Scope.Add("openid");
        foreach (var scope in provider.GetScopes())
            options.Scope.Add(scope);

        // Userinfo claims are only merged when a claim action names them. The defaults cover the
        // standard names; the configured mappings may differ.
        foreach (var claim in new[] { provider.EmailClaim, provider.EmailVerifiedClaim, provider.GivenNameClaim, provider.FamilyNameClaim, provider.NameClaim, "email_verified" })
        {
            if (!string.IsNullOrWhiteSpace(claim))
                options.ClaimActions.MapUniqueJsonKey(claim, claim);
        }

        // Behind a reverse proxy the request's own scheme/host is the internal one. The public
        // origin the instance already uses for email links (Domain:BaseUrl) is the one the IdP
        // must redirect to, and the one the admin UI tells operators to register. The handler
        // records the message's redirect_uri after this event and reuses it when it redeems the
        // code, so setting it here keeps both legs consistent.
        options.Events.OnRedirectToIdentityProvider = context =>
        {
            var baseUrl = context.HttpContext.RequestServices.GetService<IOptionsMonitor<DomainSettings>>()?.CurrentValue.BaseUrl;
            if (!string.IsNullOrWhiteSpace(baseUrl))
                context.ProtocolMessage.RedirectUri = baseUrl.TrimEnd('/') + OidcSettings.CallbackPath(key);

            return Task.CompletedTask;
        };

        options.Events.OnTokenValidated = context =>
        {
            if (context.Principal?.Identity is ClaimsIdentity identity)
            {
                var issuer = context.Principal.FindFirst("iss")?.Value
                             ?? context.Principal.FindFirst("sub")?.Issuer;
                if (!string.IsNullOrEmpty(issuer))
                    identity.AddClaim(new Claim(IssuerClaim, issuer));
                identity.AddClaim(new Claim(ProviderClaim, key));
            }

            return Task.CompletedTask;
        };

        // The IdP's error text is never reflected to the page: it is attacker-influenced input
        // (a crafted callback URL) and carries nothing the user can act on.
        options.Events.OnAccessDenied = context =>
        {
            context.Response.Redirect("/sign-in?ssoError=access_denied");
            context.HandleResponse();
            return Task.CompletedTask;
        };

        options.Events.OnRemoteFailure = context =>
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("BinStash.Server.Auth.Sso");
            logger.LogWarning(context.Failure, "OpenID Connect login via provider {Provider} failed.", key);

            context.Response.Redirect("/sign-in?ssoError=failed");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }
}
