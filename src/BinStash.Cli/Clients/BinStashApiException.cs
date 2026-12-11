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

using System.Net;
using System.Text;
using System.Text.Json;

namespace BinStash.Cli.Clients;

/// <summary>
/// An unsuccessful response from the BinStash API, carrying what the server said about it.
/// </summary>
/// <remarks>
/// <para>
/// Derives from <see cref="HttpRequestException"/> so code that already handles a failed request
/// keeps working; the difference is the message, which is built from the server's
/// <c>application/problem+json</c> <c>title</c> and <c>detail</c> instead of the bare status line
/// <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/> produces. A plain JSON string body
/// (what <c>Results.BadRequest("…")</c> sends) is used as the detail. Anything else — HTML, a stack
/// trace, binary — is never echoed; only its status is reported.
/// </para>
/// <para>
/// Parsed with <see cref="JsonDocument"/>, which needs no reflection, so it is safe under AOT.
/// </para>
/// </remarks>
public sealed class BinStashApiException : HttpRequestException
{
    /// <summary>Problem-details extension the server sets on integrity failures of its stored data.</summary>
    public const string IntegrityErrorExtension = "integrityError";

    /// <summary>Problem-details extension the server sets when its store lost chunks it had catalogued.</summary>
    public const string LostChunksExtension = "binstash-lost-chunks";

    /// <summary>The most characters of a server-supplied text that are shown.</summary>
    private const int MaxTextLength = 600;

    private BinStashApiException(string message, HttpStatusCode status, string? title, string? detail, string? integrityError)
        : base(message, null, status)
    {
        Title = title;
        Detail = detail;
        IntegrityError = integrityError;
    }

    /// <summary>The problem's <c>title</c>, if the server sent one.</summary>
    public string? Title { get; }

    /// <summary>The problem's <c>detail</c>, or a plain-string error body.</summary>
    public string? Detail { get; }

    /// <summary>
    /// Set when the server reports that its own stored data is damaged or lost — not something the
    /// request or the client did. Its value is the server's machine-readable kind of failure.
    /// </summary>
    public string? IntegrityError { get; }

    /// <summary>Whether this is a server-side integrity failure (see <see cref="IntegrityError"/>).</summary>
    public bool IsIntegrityFailure => IntegrityError is not null;

    /// <summary>Reads the body of an unsuccessful <paramref name="response"/> and builds the exception.</summary>
    public static async Task<BinStashApiException> FromResponseAsync(HttpResponseMessage response, string? operation = null, CancellationToken ct = default)
    {
        string? title = null, detail = null, integrityError = null;

        try
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                var root = json.RootElement;

                if (root.ValueKind == JsonValueKind.String)
                {
                    detail = root.GetString();
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    title = GetString(root, "title");
                    detail = GetString(root, "detail");
                    integrityError = GetString(root, IntegrityErrorExtension)
                                     ?? (root.TryGetProperty(LostChunksExtension, out _) ? "chunks-lost" : null);
                }
            }
            else if (mediaType is "text/plain")
            {
                detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or InvalidOperationException or DecoderFallbackException)
        {
            // An unreadable error body still leaves the status code to report.
        }

        return new BinStashApiException(
            BuildMessage(response, operation, Clip(title), Clip(detail), integrityError),
            response.StatusCode, Clip(title), Clip(detail), integrityError);
    }

    private static string BuildMessage(HttpResponseMessage response, string? operation, string? title, string? detail, string? integrityError)
    {
        var status = $"{(int)response.StatusCode} {response.ReasonPhrase ?? response.StatusCode.ToString()}";
        var sb = new StringBuilder();

        if (integrityError is not null)
        {
            sb.Append("The server reports that its stored data is damaged or missing");
            if (title is not null)
                sb.Append(" (").Append(title).Append(')');
            sb.Append('.');
            if (detail is not null)
                sb.Append(' ').Append(detail);
            sb.Append(" This is a problem on the server, not with this command or your input; " +
                      "contact the BinStash administrator (the server log names the affected data). [")
              .Append(status).Append(']');
            return sb.ToString();
        }

        sb.Append(operation is null ? "The server" : $"{operation}: the server")
          .Append(" answered ").Append(status);

        if (title is not null && detail is not null)
            sb.Append(": ").Append(title).Append(". ").Append(detail);
        else if (title is not null || detail is not null)
            sb.Append(": ").Append(title ?? detail);
        else
            sb.Append('.');

        // A refusal is final: say what it means and what to change, so nobody waits for a retry.
        if (response.StatusCode == HttpStatusCode.Forbidden)
            sb.Append(" The credentials were accepted but are not allowed to do this. " +
                      "For a service-account API key, check its scopes (e.g. tenant:member to read, tenant:admin to create repositories); " +
                      "for an account, ask a tenant or instance administrator for the role.");

        return sb.ToString();
    }

    private static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Clip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = text.Trim();
        return text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";
    }
}
