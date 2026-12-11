// Copyright (C) 2025-2026  Lukas Eßmann
//
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
//
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
//
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.ComponentModel.DataAnnotations;
using BinStash.Core.Auditing;
using BinStash.Core.Auth.Instance;
using BinStash.Core.Auth.Tenant;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.Tenant;
using BinStash.Server.Auth.Tokens;
using BinStash.Server.GraphQL.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.GraphQL.Features.Users;

/// <summary>
/// Account administration for instance admins: provisioning accounts, confirming addresses,
/// setting passwords and placing accounts into tenants — all without email.
/// </summary>
/// <remarks>
/// <para>
/// This is what lets an instance with no working mail delivery onboard anyone but the setup
/// admin. Sign-in requires a confirmed email, and both confirmation and invitations otherwise
/// travel by mail only.
/// </para>
/// <para>
/// Every operation is instance-admin only, checked first — before any lookup or validation — so
/// a caller without the permission learns nothing, not even whether an address has an account.
/// Tenant admins are deliberately not enough: these operations reach across tenants and touch
/// credentials, which no tenant-level role governs.
/// </para>
/// </remarks>
public sealed class UserAdminMutationService
{
    /// <summary>Tenant roles an instance admin may grant when adding a member directly.</summary>
    private static readonly string[] AssignableTenantRoles = [TenantRoles.Member, TenantRoles.Admin, TenantRoles.BillingAdmin];

    private static readonly EmailAddressAttribute EmailValidator = new();

    private readonly BinStashDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IAuthorizationService _authorizationService;
    private readonly UserManager<BinStashUser> _userManager;
    private readonly IOptions<IdentityOptions> _identityOptions;
    private readonly IAuditLogWriter _audit;
    private readonly TenantJoinService _tenantJoin;

    public UserAdminMutationService(
        BinStashDbContext db,
        IHttpContextAccessor httpContextAccessor,
        IAuthorizationService authorizationService,
        UserManager<BinStashUser> userManager,
        IOptions<IdentityOptions> identityOptions,
        IAuditLogWriter audit,
        TenantJoinService tenantJoin)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _authorizationService = authorizationService;
        _userManager = userManager;
        _identityOptions = identityOptions;
        _audit = audit;
        _tenantJoin = tenantJoin;
    }

    /// <summary>
    /// Creates an account that can sign in immediately: its email is already confirmed, so the
    /// instance's mail delivery is never involved.
    /// </summary>
    /// <remarks>
    /// In single-tenant mode the account also joins the default tenant, as self-registered and
    /// SSO-provisioned accounts do — otherwise it could sign in to an instance with nothing in it
    /// for it. It joins as a plain member with no role: unlike self-registration it never becomes
    /// the tenant's admin, even when the tenant has none yet. Multi-tenant mode joins nothing;
    /// <see cref="AddUserToTenantAsync"/> places the account explicitly.
    /// </remarks>
    public async Task<AdminUserPasswordResultGql> CreateUserAsync(CreateUserInput input, CancellationToken ct)
    {
        await EnsureInstanceAdminAsync();

        ArgumentNullException.ThrowIfNull(input);

        var email = input.Email?.Trim() ?? string.Empty;
        var firstName = input.FirstName?.Trim() ?? string.Empty;
        var lastName = input.LastName?.Trim() ?? string.Empty;
        var middleName = string.IsNullOrWhiteSpace(input.MiddleName) ? null : input.MiddleName.Trim();

        var errors = new List<string>();
        if (string.IsNullOrEmpty(email) || !EmailValidator.IsValid(email))
            errors.Add("A valid email address is required.");
        if (string.IsNullOrEmpty(firstName))
            errors.Add("First name is required.");
        if (string.IsNullOrEmpty(lastName))
            errors.Add("Last name is required.");
        if (errors.Count > 0)
            throw Validation(string.Join(" ", errors));

        if (await _userManager.FindByEmailAsync(email) is not null)
            throw Validation("An account with this email address already exists.");

        // Resolved before the account exists, so a stale default tenant cannot fail the membership
        // insert after CreateAsync — which would leave an account whose generated password is lost.
        var defaultTenantId = await _tenantJoin.ResolveDefaultTenantAsync(ct);

        var generatedPassword = string.IsNullOrEmpty(input.Password)
            ? InitialPasswordGenerator.Generate(_identityOptions.Value.Password)
            : null;

        var user = new BinStashUser
        {
            Id = Guid.CreateVersion7(),
            Email = email,
            UserName = email,
            // The admin vouches for the address, which is the point: there is no mail to confirm it with.
            EmailConfirmed = true,
            FirstName = firstName,
            MiddleName = middleName,
            LastName = lastName,
            // Mirrors the setup wizard's admin: an account provisioned by an admin has nothing left to onboard.
            OnboardingCompleted = true
        };

        var result = await _userManager.CreateAsync(user, generatedPassword ?? input.Password!);
        if (!result.Succeeded)
            throw Validation(result);

        var joinedTenantId = defaultTenantId is { } tenantId && await _tenantJoin.JoinAsMemberAsync(user.Id, tenantId, ct)
            ? tenantId
            : (Guid?)null;

        await _audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.UserCreatedByAdmin,
            InstanceScoped = true,
            TargetType = nameof(BinStashUser),
            TargetId = user.Id.ToString(),
            TargetName = user.Email,
            Metadata = new Dictionary<string, object?>
            {
                ["emailConfirmed"] = true,
                ["passwordGenerated"] = generatedPassword is not null,
                ["tenantId"] = joinedTenantId
            }
        }, ct);

        if (joinedTenantId is { } joined)
        {
            // Also on the tenant's own trail, as AddUserToTenantAsync records it, so the tenant's
            // admins can see who joined and how.
            await _audit.WriteAsync(new AuditEntryDraft
            {
                Action = AuditActions.MemberAddedByAdmin,
                TenantId = joined,
                TargetType = nameof(TenantMember),
                TargetId = user.Id.ToString(),
                TargetName = user.Email,
                Metadata = new Dictionary<string, object?>
                {
                    ["roles"] = Array.Empty<string>(),
                    ["reason"] = "single_tenant_default"
                }
            }, ct);
        }

        return new AdminUserPasswordResultGql { User = ToGql(user), GeneratedPassword = generatedPassword };
    }

    /// <summary>
    /// Marks an account's email address as confirmed, for an account that registered (or was
    /// invited) on an instance that could not deliver the confirmation mail.
    /// </summary>
    public async Task<UserGql> ConfirmUserEmailAsync(Guid userId, CancellationToken ct)
    {
        await EnsureInstanceAdminAsync();

        var user = await FindUserAsync(userId);

        // Idempotent: confirming a confirmed address changes nothing and is not worth an audit entry.
        if (user.EmailConfirmed)
            return ToGql(user);

        // Through Identity's own token round-trip rather than flipping the flag, so the store sees
        // exactly the change the /confirmEmail endpoint would make.
        var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        var result = await _userManager.ConfirmEmailAsync(user, token);
        if (!result.Succeeded)
            throw Validation(result);

        await _audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.UserEmailConfirmedByAdmin,
            InstanceScoped = true,
            TargetType = nameof(BinStashUser),
            TargetId = user.Id.ToString(),
            TargetName = user.Email
        }, ct);

        return ToGql(user);
    }

    /// <summary>
    /// Sets a new password on an account and stops its existing sessions from being renewed.
    /// </summary>
    /// <remarks>
    /// Refresh tokens are revoked explicitly because <c>/refresh</c> does not check the security
    /// stamp: without this a reset — typically done because a password leaked or the user lost
    /// it — would leave every existing bearer session renewable indefinitely. Access tokens and
    /// cookies already issued are not cut off; they lapse on their own short expiry (and the
    /// security stamp change). A lockout from
    /// failed attempts is cleared too, since a user who has forgotten their password is usually
    /// also locked out by the time they ask an admin.
    /// <para>
    /// This is the break-glass path, and it is deliberately not subject to the restrictions on
    /// self-service reset (<c>/api/auth/forgotPassword</c>, <c>/resetPassword</c>): it works while
    /// password sign-in is disabled for non-admins, and it can give an SSO-only account a local
    /// password. Only an instance admin can call it, and every use is audited.
    /// </para>
    /// </remarks>
    public async Task<AdminUserPasswordResultGql> ResetUserPasswordAsync(ResetUserPasswordInput input, CancellationToken ct)
    {
        await EnsureInstanceAdminAsync();

        ArgumentNullException.ThrowIfNull(input);

        var user = await FindUserAsync(input.UserId);

        var generatedPassword = string.IsNullOrEmpty(input.NewPassword)
            ? InitialPasswordGenerator.Generate(_identityOptions.Value.Password)
            : null;

        // Token round-trip rather than RemovePassword + AddPassword: a new password that fails
        // validation must leave the old one in place, not leave the account with none.
        var token = await _userManager.GeneratePasswordResetTokenAsync(user);
        var result = await _userManager.ResetPasswordAsync(user, token, generatedPassword ?? input.NewPassword!);
        if (!result.Succeeded)
            throw Validation(result);

        if (await _userManager.IsLockedOutAsync(user))
            await _userManager.SetLockoutEndDateAsync(user, null);
        await _userManager.ResetAccessFailedCountAsync(user);

        // ResetPasswordAsync has already rotated the security stamp; the refresh tokens are what it misses.
        var revokedSessions = await RefreshTokenRevocation.RevokeActiveAsync(_db, user.Id, ct);

        await _audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.UserPasswordResetByAdmin,
            InstanceScoped = true,
            TargetType = nameof(BinStashUser),
            TargetId = user.Id.ToString(),
            TargetName = user.Email,
            Metadata = new Dictionary<string, object?>
            {
                ["passwordGenerated"] = generatedPassword is not null,
                ["revokedSessions"] = revokedSessions
            }
        }, ct);

        return new AdminUserPasswordResultGql { User = ToGql(user), GeneratedPassword = generatedPassword };
    }

    /// <summary>
    /// Adds an existing account to a tenant with the given roles, without an invitation.
    /// </summary>
    /// <remarks>
    /// Invitations are bearer codes delivered by mail and are not bound to the account that
    /// redeems them; an instance admin who already knows which account should join has no use for
    /// one. The tenant is named explicitly rather than taken from the request's tenant context,
    /// because an instance admin is usually not a member of the tenant being staffed.
    /// </remarks>
    public async Task<TenantMemberGql> AddUserToTenantAsync(AddUserToTenantInput input, CancellationToken ct)
    {
        await EnsureInstanceAdminAsync();

        ArgumentNullException.ThrowIfNull(input);

        var roles = NormalizeRoles(input.Roles);

        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == input.TenantId, ct)
            ?? throw NotFound("Tenant not found.");

        var user = await FindUserAsync(input.UserId);

        if (await _db.TenantMembers.AnyAsync(tm => tm.TenantId == tenant.Id && tm.UserId == user.Id, ct))
            throw Validation("This account is already a member of the tenant.");

        var joinedAt = DateTimeOffset.UtcNow;

        await _db.TenantMembers.AddAsync(new TenantMember
        {
            TenantId = tenant.Id,
            UserId = user.Id,
            JoinedAt = joinedAt
        }, ct);

        await _db.TenantRoleAssignments.AddRangeAsync(roles.Select(roleName => new TenantRoleAssignment
        {
            TenantId = tenant.Id,
            UserId = user.Id,
            RoleName = roleName,
            GrantedAt = joinedAt
        }), ct);

        await _db.SaveChangesAsync(ct);

        await _audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.MemberAddedByAdmin,
            // Explicit: the request's ambient tenant, if any, is not the one being changed.
            TenantId = tenant.Id,
            TargetType = nameof(TenantMember),
            TargetId = user.Id.ToString(),
            TargetName = user.Email,
            Metadata = new Dictionary<string, object?> { ["roles"] = roles }
        }, ct);

        return new TenantMemberGql
        {
            Id = user.Id,
            Email = user.Email ?? string.Empty,
            FirstName = user.FirstName,
            LastName = user.LastName,
            JoinedAt = joinedAt,
            Roles = roles
        };
    }

    /// <summary>
    /// Restricts the requested roles to the ones the tenant authorization model knows, in their
    /// canonical spelling. An unknown name is refused rather than stored: a stored role nobody
    /// checks for is a grant that looks meaningful in the member list and does nothing.
    /// </summary>
    private static string[] NormalizeRoles(IReadOnlyList<string>? requested)
    {
        if (requested is null || requested.Count == 0)
            throw Validation("At least one role is required.");

        var roles = new List<string>();
        foreach (var name in requested)
        {
            var canonical = AssignableTenantRoles.FirstOrDefault(r => string.Equals(r, name?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw Validation($"Unknown tenant role '{name}'. Allowed roles: {string.Join(", ", AssignableTenantRoles)}.");
            if (!roles.Contains(canonical))
                roles.Add(canonical);
        }

        return [.. roles];
    }

    private async Task<BinStashUser> FindUserAsync(Guid userId)
        => await _userManager.FindByIdAsync(userId.ToString()) ?? throw NotFound("User not found.");

    private async Task EnsureInstanceAdminAsync()
    {
        var user = _httpContextAccessor.HttpContext?.User ?? throw new GraphQLException("No user context.");
        await GraphQlAuth.EnsureInstancePermissionAsync(user, _authorizationService, InstancePermission.Admin);
    }

    private static UserGql ToGql(BinStashUser user) => new()
    {
        Id = user.Id,
        Email = user.Email ?? string.Empty,
        FirstName = user.FirstName,
        MiddleName = user.MiddleName,
        LastName = user.LastName,
        IsEmailVerified = user.EmailConfirmed,
        IsOnboardingCompleted = user.OnboardingCompleted
    };

    private static GraphQLException Validation(string message)
        => new(ErrorBuilder.New().SetMessage(message).SetCode("VALIDATION").Build());

    private static GraphQLException Validation(IdentityResult result)
        => Validation(string.Join(" ", result.Errors.Select(e => e.Description)));

    private static GraphQLException NotFound(string message)
        => new(ErrorBuilder.New().SetMessage(message).SetCode("NOT_FOUND").Build());
}
