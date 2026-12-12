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

using BinStash.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Auth.Tokens;

/// <summary>
/// Ends an account's renewable bearer sessions.
/// </summary>
/// <remarks>
/// A refresh token is not bound to the security stamp, so a password change alone would leave every
/// refresh token renewable for its full 30 days. Every path that replaces a password because the old
/// one may be known to someone else — the admin reset, the self-service reset and the self-service
/// change — and disabling an account call this. Cookie sessions and access tokens already issued are
/// ended by the security stamp change, which <c>AccountSessionValidator</c> checks on every request.
/// </remarks>
public static class RefreshTokenRevocation
{
    /// <summary>
    /// Marks every unexpired, unrevoked refresh token of the user as revoked and saves.
    /// </summary>
    /// <returns>The number of tokens revoked.</returns>
    public static async Task<int> RevokeActiveAsync(BinStashDbContext db, Guid userId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var activeTokens = await db.UserRefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now)
            .ToListAsync(ct);

        foreach (var refreshToken in activeTokens)
            refreshToken.RevokedAt = now;

        await db.SaveChangesAsync(ct);
        return activeTokens.Count;
    }
}
