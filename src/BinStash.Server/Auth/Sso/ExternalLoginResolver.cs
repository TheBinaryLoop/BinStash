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

using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Auth.Sso;

public enum SsoResolutionOutcome
{
    /// <summary>The (issuer, subject) pair was already linked to an account.</summary>
    ExistingLogin,

    /// <summary>The identity was linked to an existing account by a verified email address.</summary>
    LinkedByVerifiedEmail,

    /// <summary>A new account was created for the identity (just-in-time provisioning).</summary>
    Provisioned
}

public enum SsoFailure
{
    None,

    /// <summary>The IdP sent no email, so the identity can neither be linked nor provisioned.</summary>
    MissingEmail,

    /// <summary>The email was not asserted as verified and the provider does not trust it anyway.</summary>
    EmailNotVerified,

    EmailDomainNotAllowed,

    /// <summary>No account matched and the provider does not create accounts.</summary>
    ProvisioningDisabled,

    /// <summary>
    /// A local account holds the address but never confirmed it. It may have been registered by
    /// someone else, with a password they still know — linking would hand them the IdP user's
    /// session (account pre-hijacking).
    /// </summary>
    UnconfirmedLocalAccount,

    /// <summary>
    /// The matching account is an instance admin or uses two-factor authentication. Linking it
    /// implicitly would let IdP control replace a stronger local credential, so it is refused.
    /// </summary>
    PrivilegedAccount,

    AccountDisabled,
    LockedOut,

    /// <summary>The account exists but Identity would not let it sign in (e.g. unconfirmed email).</summary>
    NotAllowed,

    ProvisioningFailed
}

public sealed record SsoResolution(BinStashUser? User, SsoResolutionOutcome? Outcome, SsoFailure Failure, Guid? JoinedTenantId = null)
{
    public bool Succeeded => Failure == SsoFailure.None && User is not null;

    public static SsoResolution Fail(SsoFailure failure, BinStashUser? user = null) => new(user, null, failure);
}

/// <summary>
/// Maps an IdP-vouched identity onto a BinStash account. This is the security boundary of single
/// sign-on: everything the IdP says is input, and the rules below decide what it may claim.
/// </summary>
/// <remarks>
/// Order of resolution:
/// <list type="number">
/// <item>An external login already keyed on (issuer, subject) wins, regardless of email.</item>
/// <item>Otherwise the email must be trusted: <c>email_verified=true</c>, or the provider's
/// explicit (default-off) opt-in to trust unverified email.</item>
/// <item>An existing, confirmed, non-privileged account with that email is linked.</item>
/// <item>Otherwise, if provisioning is on, an account is created, email-confirmed, and joined to
/// the default tenant as a plain member.</item>
/// </list>
/// Every path ends with the same checks a password login is subject to: disabled, locked out,
/// and Identity's own sign-in requirements.
/// </remarks>
public sealed class ExternalLoginResolver(
    UserManager<BinStashUser> userManager,
    BinStashDbContext db,
    IOptionsMonitor<TenancySettings> tenancy,
    ILogger<ExternalLoginResolver> logger)
{
    public const string InstanceAdminRole = "InstanceAdmin";

    public async Task<SsoResolution> ResolveAsync(ExternalIdentity identity, OidcProviderSettings provider, string providerDisplayName, CancellationToken ct = default)
    {
        // 1. Established link. The email is deliberately not consulted: a person whose address
        //    changed at the IdP is still the same subject.
        var linked = await userManager.FindByLoginAsync(identity.Issuer, identity.Subject);
        if (linked is not null)
        {
            var refusal = await CheckCanSignInAsync(linked);
            return refusal is SsoFailure.None
                ? new SsoResolution(linked, SsoResolutionOutcome.ExistingLogin, SsoFailure.None)
                : SsoResolution.Fail(refusal, linked);
        }

        // 2. Everything from here keys on the email, so it has to be one the IdP vouches for.
        if (string.IsNullOrWhiteSpace(identity.Email))
            return SsoResolution.Fail(SsoFailure.MissingEmail);

        if (!identity.EmailVerified && !provider.TrustEmailWithoutVerifiedClaim)
            return SsoResolution.Fail(SsoFailure.EmailNotVerified);

        if (!IsDomainAllowed(identity.Email, provider.GetAllowedEmailDomains()))
            return SsoResolution.Fail(SsoFailure.EmailDomainNotAllowed);

        var login = new UserLoginInfo(identity.Issuer, identity.Subject, providerDisplayName);

        // 3. Link to an existing account by email.
        var existing = await userManager.FindByEmailAsync(identity.Email);
        if (existing is not null)
        {
            if (!await userManager.IsEmailConfirmedAsync(existing))
                return SsoResolution.Fail(SsoFailure.UnconfirmedLocalAccount, existing);

            if (await userManager.GetTwoFactorEnabledAsync(existing) || await userManager.IsInRoleAsync(existing, InstanceAdminRole))
                return SsoResolution.Fail(SsoFailure.PrivilegedAccount, existing);

            var refusal = await CheckCanSignInAsync(existing);
            if (refusal is not SsoFailure.None)
                return SsoResolution.Fail(refusal, existing);

            var added = await userManager.AddLoginAsync(existing, login);
            if (!added.Succeeded)
            {
                logger.LogWarning("Linking an external login to user {UserId} failed: {Errors}", existing.Id, Describe(added));
                return SsoResolution.Fail(SsoFailure.ProvisioningFailed, existing);
            }

            return new SsoResolution(existing, SsoResolutionOutcome.LinkedByVerifiedEmail, SsoFailure.None);
        }

        // 4. Just-in-time provisioning.
        if (!provider.AutoProvision)
            return SsoResolution.Fail(SsoFailure.ProvisioningDisabled);

        var (firstName, lastName) = ResolveNames(identity);
        var user = new BinStashUser
        {
            Id = Guid.CreateVersion7(),
            UserName = identity.Email,
            Email = identity.Email,
            // The IdP vouched for the address (or the operator chose to trust it), which is what
            // a confirmation mail would otherwise establish. RequireConfirmedEmail stays on.
            EmailConfirmed = true,
            FirstName = firstName,
            LastName = lastName
        };

        var created = await userManager.CreateAsync(user);
        if (!created.Succeeded)
        {
            logger.LogWarning("Provisioning an SSO user failed: {Errors}", Describe(created));
            return SsoResolution.Fail(SsoFailure.ProvisioningFailed);
        }

        var linkedNew = await userManager.AddLoginAsync(user, login);
        if (!linkedNew.Succeeded)
        {
            logger.LogWarning("Linking the external login of provisioned user {UserId} failed: {Errors}", user.Id, Describe(linkedNew));
            await userManager.DeleteAsync(user);
            return SsoResolution.Fail(SsoFailure.ProvisioningFailed);
        }

        var tenantId = await JoinDefaultTenantAsync(user.Id, provider, ct);
        return new SsoResolution(user, SsoResolutionOutcome.Provisioned, SsoFailure.None, tenantId);
    }

    /// <summary>
    /// The checks a password login is subject to, applied to an SSO login.
    /// </summary>
    internal async Task<SsoFailure> CheckCanSignInAsync(BinStashUser user)
    {
        // Disabled and anonymized accounts alike.
        if (user.Status != UserStatus.Active)
            return SsoFailure.AccountDisabled;

        if (await userManager.IsLockedOutAsync(user))
            return SsoFailure.LockedOut;

        if (userManager.Options.SignIn.RequireConfirmedEmail && !await userManager.IsEmailConfirmedAsync(user))
            return SsoFailure.NotAllowed;

        return SsoFailure.None;
    }

    internal static bool IsDomainAllowed(string email, IReadOnlyList<string> allowedDomains)
    {
        if (allowedDomains.Count == 0)
            return true;

        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
            return false;

        var domain = email[(at + 1)..].ToLowerInvariant();
        return allowedDomains.Contains(domain, StringComparer.OrdinalIgnoreCase);
    }

    internal static (string FirstName, string LastName) ResolveNames(ExternalIdentity identity)
    {
        var first = identity.GivenName?.Trim();
        var last = identity.FamilyName?.Trim();

        if (string.IsNullOrEmpty(first) && string.IsNullOrEmpty(last) && !string.IsNullOrWhiteSpace(identity.Name))
        {
            var parts = identity.Name.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            first = parts[0];
            last = parts.Length > 1 ? parts[1] : null;
        }

        if (string.IsNullOrEmpty(first))
            first = identity.Email is { } email && email.Contains('@') ? email[..email.IndexOf('@')] : "SSO";

        return (first, last ?? string.Empty);
    }

    /// <summary>
    /// Adds the new account to the configured tenant as a member with no role assignment — the
    /// lowest privilege there is. Deliberately not <c>TenantJoinService</c>, which makes the first
    /// joiner of a single-tenant instance its admin.
    /// </summary>
    private async Task<Guid?> JoinDefaultTenantAsync(Guid userId, OidcProviderSettings provider, CancellationToken ct)
    {
        Guid tenantId;
        if (!string.IsNullOrWhiteSpace(provider.DefaultTenantId))
        {
            if (!Guid.TryParse(provider.DefaultTenantId, out tenantId))
            {
                logger.LogWarning("The SSO provider's DefaultTenantId '{TenantId}' is not a GUID; the new user joins no tenant.", provider.DefaultTenantId);
                return null;
            }
        }
        else
        {
            var settings = tenancy.CurrentValue;
            if (settings.Mode != TenancyMode.Single || settings.DefaultTenantId == Guid.Empty)
                return null;
            tenantId = settings.DefaultTenantId;
        }

        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct))
        {
            logger.LogWarning("The SSO default tenant {TenantId} does not exist; the new user joins no tenant.", tenantId);
            return null;
        }

        if (!await db.TenantMembers.AnyAsync(m => m.TenantId == tenantId && m.UserId == userId, ct))
        {
            db.TenantMembers.Add(new TenantMember
            {
                TenantId = tenantId,
                UserId = userId,
                JoinedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        return tenantId;
    }

    private static string Describe(IdentityResult result) =>
        string.Join("; ", result.Errors.Select(e => e.Code));
}
