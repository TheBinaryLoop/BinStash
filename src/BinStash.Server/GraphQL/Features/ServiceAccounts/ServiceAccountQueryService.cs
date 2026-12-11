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

using BinStash.Core.Auth;
using BinStash.Core.Auth.Tenant;
using BinStash.Infrastructure.Data;
using BinStash.Server.GraphQL.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.GraphQL.Features.ServiceAccounts;

public sealed class ServiceAccountQueryService
{
    private readonly BinStashDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IAuthorizationService _authorizationService;

    public ServiceAccountQueryService(BinStashDbContext db, IHttpContextAccessor httpContextAccessor, IAuthorizationService authorizationService)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _authorizationService = authorizationService;
    }
    
    public async Task<IQueryable<ServiceAccountGql>> GetServiceAccountsAsync(CancellationToken ct)
    {
        var tenantContext = GraphQlAuth.EnsureTenantResolved(_httpContextAccessor);

        var user = _httpContextAccessor.HttpContext?.User ?? throw new GraphQLException("No user context.");

        await GraphQlAuth.EnsureTenantPermissionAsync(user, _authorizationService, tenantContext.TenantId, TenantPermission.Admin);

        return _db.ServiceAccounts
            .AsNoTracking()
            .Where(r => r.TenantId == tenantContext.TenantId)
            .Select(r => new ServiceAccountGql
            {
                Id = r.Id,
                Name = r.Name,
                CreatedAt = r.CreatedAt,
                IsDisabled = r.Disabled
            });
    }

    public async Task<List<ApiKeyInfoGql>> GetApiKeysAsync(Guid serviceAccountId, CancellationToken ct)
    {
        var tenantContext = GraphQlAuth.EnsureTenantResolved(_httpContextAccessor);
        var user = _httpContextAccessor.HttpContext?.User ?? throw new GraphQLException("No user context.");
        await GraphQlAuth.EnsureTenantPermissionAsync(user, _authorizationService, tenantContext.TenantId, TenantPermission.Admin);

        var serviceAccountExists = await _db.ServiceAccounts
            .AnyAsync(x => x.Id == serviceAccountId && x.TenantId == tenantContext.TenantId, ct);
        if (!serviceAccountExists)
            throw new GraphQLException("Service account not found.");

        return await _db.ApiKeys
            .AsNoTracking()
            .Where(x => x.SubjectType == SubjectType.ServiceAccount && x.SubjectId == serviceAccountId)
            .Select(x => new ApiKeyInfoGql
            {
                Id = x.Id,
                DisplayName = x.DisplayName,
                CreatedAt = x.CreatedAt,
                ExpiresAt = x.ExpiresAt,
                LastUsedAt = x.LastUsedAt,
                IsActive = x.IsActive,
                Scopes = x.Scopes
            })
            .ToListAsync(ct);
    }
}