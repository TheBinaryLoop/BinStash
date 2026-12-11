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
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Auth.Accounts;

/// <summary>
/// Identity's sign-in manager, with an account that is not <see cref="UserStatus.Active"/> refused
/// everywhere Identity asks whether it may sign in.
/// </summary>
/// <remarks>
/// <see cref="SignInManager{TUser}.CanSignInAsync"/> is the pre-sign-in check of password, two-factor,
/// recovery-code and passkey sign-in alike, so one override covers all of them; a refused account
/// gets <see cref="SignInResult.NotAllowed"/>, the answer an unconfirmed account already gets.
/// </remarks>
public sealed class BinStashSignInManager(
    UserManager<BinStashUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<BinStashUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<BinStashUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<BinStashUser> confirmation)
    : SignInManager<BinStashUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(BinStashUser user)
    {
        if (user.Status != UserStatus.Active)
        {
            Logger.LogDebug("User {UserId} cannot sign in: the account is {Status}.", user.Id, user.Status);
            return false;
        }

        return await base.CanSignInAsync(user);
    }
}
