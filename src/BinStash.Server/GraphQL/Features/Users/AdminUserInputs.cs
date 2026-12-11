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

namespace BinStash.Server.GraphQL.Features.Users;

public sealed class CreateUserInput
{
    public required string Email { get; init; }
    public required string FirstName { get; init; }
    public string? MiddleName { get; init; }
    public required string LastName { get; init; }

    /// <summary>
    /// The initial password. Leave null to have the server generate one, which is then returned
    /// once in the result.
    /// </summary>
    public string? Password { get; init; }
}

public sealed class ResetUserPasswordInput
{
    public required Guid UserId { get; init; }

    /// <summary>The new password. Leave null to have the server generate one.</summary>
    public string? NewPassword { get; init; }
}

public sealed class AddUserToTenantInput
{
    public required Guid UserId { get; init; }
    public required Guid TenantId { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
}
