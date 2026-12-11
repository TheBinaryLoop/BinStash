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

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;

namespace BinStash.Server.Auth.Accounts;

/// <summary>
/// Wires the account gate into Identity and the JWT bearer handler. <c>Program.cs</c> and the test
/// hosts both call these, so the tests exercise the production wiring rather than a copy of it.
/// </summary>
public static class AccountGateExtensions
{
    /// <summary>
    /// Refuses sign-in to accounts that are not active (<see cref="BinStashSignInManager"/>) and
    /// re-validates Identity's application cookie on every request
    /// (<see cref="AccountSessionValidator.ValidateCookieAsync"/>), after Identity's own validator.
    /// </summary>
    public static IdentityBuilder AddBinStashAccountGate(this IdentityBuilder builder)
    {
        builder.AddSignInManager<BinStashSignInManager>();

        builder.Services.ConfigureApplicationCookie(options =>
        {
            var identityValidator = options.Events.OnValidatePrincipal;
            options.Events.OnValidatePrincipal = async context =>
            {
                await identityValidator(context);
                await AccountSessionValidator.ValidateCookieAsync(context);
            };

            // A session ended by the gate has to reach the web app as the 401 it handles (and a
            // refusal as 403), not as Identity's default redirect to /Account/Login — a page this
            // app does not have, which the SPA fallback would answer with index.html and a 200.
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });

        return builder;
    }

    /// <summary>
    /// Refuses access tokens whose account is no longer active or whose security stamp changed
    /// (<see cref="AccountSessionValidator.ValidateBearerAsync"/>).
    /// </summary>
    public static JwtBearerOptions AddBinStashAccountGate(this JwtBearerOptions options)
    {
        var previous = options.Events.OnTokenValidated;
        options.Events.OnTokenValidated = async context =>
        {
            await previous(context);
            if (context.Result is null)
                await AccountSessionValidator.ValidateBearerAsync(context);
        };
        return options;
    }
}
