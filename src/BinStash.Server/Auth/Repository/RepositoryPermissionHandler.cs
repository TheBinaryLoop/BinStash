// Copyright (C) 2025  Lukas Eßmann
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

using System.Security.Claims;
using BinStash.Core.Auth;
using BinStash.Core.Auth.Repository;
using BinStash.Core.Auth.Tenant;
using BinStash.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Auth.Repository;

public class RepositoryPermissionHandler(BinStashDbContext db) : AuthorizationHandler<RepositoryPermissionRequirement, RepositoryAuthResource>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, RepositoryPermissionRequirement requirement, RepositoryAuthResource resource)
    {
        var userIdStr = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!Guid.TryParse(userIdStr, out var userId))
            return;

        // The repository must belong to the tenant the request is made under, whoever the caller
        // is. Checked first, before any override: an admin of one tenant (or of the instance) who
        // names another tenant's repository under a tenant they do administer would otherwise pass
        // on the strength of the wrong tenant. Every later check is therefore about the right one.
        var repoInTenant = await db.Repositories
            .AnyAsync(r => r.Id == resource.RepoId && r.TenantId == resource.TenantId);

        if (!repoInTenant)
            return;

        // Machine subjects (service-account API keys) are authorized by key scopes, and only for
        // repositories belonging to the tenant the service account itself belongs to.
        // tenant:member grants Read/Write (publish); tenant:admin additionally grants repo Admin.
        if (context.User.FindFirstValue("auth_type") == "machine")
        {
            var ownsTenant = await db.ServiceAccounts
                .AnyAsync(sa => sa.Id == userId && sa.TenantId == resource.TenantId);

            if (ownsTenant)
            {
                var scopes = context.User.FindAll("scope").Select(c => c.Value).ToList();
                var granted = requirement.Permission switch
                {
                    RepositoryPermission.Read or RepositoryPermission.Write =>
                        scopes.Contains(TenantScopes.Member) || scopes.Contains(TenantScopes.Admin),
                    RepositoryPermission.Admin => scopes.Contains(TenantScopes.Admin),
                    _ => false
                };
                if (granted)
                    context.Succeed(requirement);
            }

            return;
        }

        // Instance admins may act in any tenant, but still only through the tenant that owns the
        // repository (checked above).
        var isInstanceAdmin = await db.UserRoles.Where(ur => ur.UserId == userId)
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r)
            .AnyAsync(r => r.Name == "InstanceAdmin");
        
        if (isInstanceAdmin)
        {
            context.Succeed(requirement);
            return;
        }
        
        // Must be tenant member
        var isMember = await db.TenantMembers.AnyAsync(m => m.TenantId == resource.TenantId && m.UserId == userId);

        if (!isMember)
            return;
        
        // Tenant-admin override, for repositories of this tenant only (checked above).
        var isTenantAdmin = await db.TenantRoleAssignments.AnyAsync(r =>
            r.TenantId == resource.TenantId &&
            r.UserId == userId &&
            r.RoleName == "TenantAdmin");
        
        if (isTenantAdmin)
        {
            context.Succeed(requirement);
            return;
        }
        
        // Direct user assignment
        var role = await db.RepositoryRoleAssignments
            .Where(a =>
                a.RepositoryId == resource.RepoId &&
                a.SubjectType == SubjectType.User &&
                a.SubjectId == userId)
            .Select(a => a.RoleName)
            .SingleOrDefaultAsync();
        
        if (role is not null && RepositoryRoles.Allows(role, requirement.Permission))
        {
            context.Succeed(requirement);
            return;
        }
        
        // group-based assignment
        var groupIds = await db.UserGroupMembers
            .Join(db.UserGroups, gm => gm.GroupId, g => g.Id, (gm, g) => new { gm, g })
            .Where(x => x.gm.UserId == userId && x.g.TenantId == resource.TenantId)
            .Select(x => x.gm.GroupId)
            .ToListAsync();

        if (groupIds.Count > 0)
        {
            var groupRole = await db.RepositoryRoleAssignments
                .Where(a => a.RepositoryId == resource.RepoId
                            && a.SubjectType == SubjectType.Group
                            && groupIds.Contains(a.SubjectId))
                .Select(a => a.RoleName)
                .FirstOrDefaultAsync();

            if (groupRole is not null && RepositoryRoles.Allows(groupRole, requirement.Permission))
            {
                context.Succeed(requirement);
            }
        }
    }
}