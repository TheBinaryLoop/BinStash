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

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BinStash.Cli.Versioning;

namespace BinStash.Cli.Auth;

/// <summary>
/// Puts the credential on every request. With a <c>tokenRenewer</c> (stored sign-in only), a
/// <c>401</c> to a bearer request renews the session once and sends the request once more.
/// </summary>
/// <remarks>
/// A locally unexpired access token can still be refused: the server binds it to the account's
/// session, so a password change, disable/enable, or a token minted before that binding existed
/// ends it early. Renewing on expiry alone would leave the CLI failing until the token runs out.
/// Only requests whose body can be sent twice are resent; for a streamed upload the session is
/// renewed and the user is told to run the command again.
/// </remarks>
public sealed class AuthHeaderHandler : DelegatingHandler
{
    private readonly Func<Task<string>> _authTokenFactory;
    private readonly string _authScheme;
    private readonly Func<string, CancellationToken, Task<string>>? _tokenRenewer;

    /// <param name="tokenRenewer">
    /// Given the refused access token, returns a renewed one (or throws
    /// <see cref="CliAuthenticationException"/>). Null for credentials that cannot be renewed
    /// (<c>--token</c>, <c>--api-key</c>): their 401 is returned as it is.
    /// </param>
    public AuthHeaderHandler(Func<Task<string>> authTokenFactory, string authScheme = "Bearer", Func<string, CancellationToken, Task<string>>? tokenRenewer = null)
    {
        _authTokenFactory = authTokenFactory;
        _authScheme = authScheme;
        _tokenRenewer = tokenRenewer;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await _authTokenFactory();
        request.Headers.Authorization = new AuthenticationHeaderValue(_authScheme, token);
        request.Headers.TryAddWithoutValidation("X-BinStash-Cli-Version", CliVersion.Value);
        var response = await base.SendAsync(request, cancellationToken);

        if (response.StatusCode != HttpStatusCode.Unauthorized
            || _tokenRenewer is null
            || !string.Equals(_authScheme, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return response;
        }

        var renewed = await _tokenRenewer(token, cancellationToken);

        if (!CanBeSentAgain(request.Content))
        {
            response.Dispose();
            throw CliAuthenticationException.RenewedDuringUpload(request.RequestUri ?? new Uri("http://unknown/"));
        }

        // Once: a second 401 with a fresh token is the server's answer, not a stale session.
        response.Dispose();
        request.Headers.Authorization = new AuthenticationHeaderValue(_authScheme, renewed);
        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Whether the body can be produced a second time. Buffered content (bytes, strings, forms of
    /// them) and <see cref="JsonContent"/> (which serialises its value again) can; a stream or a
    /// pipe has already been consumed.
    /// </summary>
    internal static bool CanBeSentAgain(HttpContent? content) =>
        content is null or ByteArrayContent or JsonContent;
}