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

namespace BinStash.Cli.Auth;

/// <summary>
/// The stored sign-in can no longer be used, or was just renewed under a request that cannot be
/// sent a second time. The message says what to do; the command exits with
/// <see cref="Commands.CliExitCodes.Failure"/>.
/// </summary>
public sealed class CliAuthenticationException : Exception
{
    private CliAuthenticationException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>No stored sign-in exists for <paramref name="server"/>.</summary>
    public static CliAuthenticationException NotLoggedIn(Uri server) =>
        new($"Not logged in to {Root(server)}. Run 'auth login --url {Root(server)}' to sign in, " +
            "or pass --token or --api-key.");

    /// <summary>
    /// The server refused both the access token and the refresh token: the session expired or was
    /// ended on the server (password change, account disabled, signed out everywhere).
    /// </summary>
    public static CliAuthenticationException SessionEnded(Uri server, Exception? inner = null) =>
        new($"Your session on {Root(server)} has ended (it expired, the password was changed, or the account " +
            $"was disabled or signed out). Run 'auth login --url {Root(server)}' to sign in again.", inner);

    /// <summary>
    /// The server refused the access token of a request whose body cannot be sent twice (a streamed
    /// upload). The session has been renewed, so running the command again works.
    /// </summary>
    public static CliAuthenticationException RenewedDuringUpload(Uri server) =>
        new($"The server on {Root(server)} refused the access token of an upload that cannot be repeated " +
            "automatically. The session has been renewed; run the command again.");

    private static string Root(Uri server) => server.GetLeftPart(UriPartial.Authority);
}
