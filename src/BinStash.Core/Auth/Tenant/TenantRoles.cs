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

namespace BinStash.Core.Auth.Tenant;

public static class TenantRoles
{
    public const string Member = "TenantMember";
    public const string Admin = "TenantAdmin";
    public const string BillingAdmin = "TenantBillingAdmin";

    public static bool Allows(string role, TenantPermission perm) => perm switch
    {
        TenantPermission.Member => role is Member or Admin,
        TenantPermission.Admin => role is Admin,
        _ => false
    };
}