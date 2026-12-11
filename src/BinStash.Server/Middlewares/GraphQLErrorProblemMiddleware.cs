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

using Microsoft.AspNetCore.Mvc;

namespace BinStash.Server.Middlewares;

/// <summary>
/// Turns a <see cref="GraphQLException"/> that escapes a REST endpoint into the status it means,
/// with an <c>application/problem+json</c> body, instead of an anonymous 500.
/// </summary>
/// <remarks>
/// <para>
/// The REST surface for the CLI (<c>CliApiEndpoints</c>) deliberately delegates to the same
/// services the GraphQL resolvers use, and those services report refusals by throwing
/// <see cref="GraphQLException"/> — which HotChocolate turns into a GraphQL error, but which a
/// minimal-API handler lets escape. Unhandled, a caller without permission got a body-less 500,
/// and the CLI, which retries server errors, spent a minute of back-off before failing.
/// </para>
/// <para>
/// Mapping it here rather than in each handler covers every REST endpoint that calls a GraphQL
/// service, including ones added later. GraphQL requests never get here: HotChocolate handles
/// the exceptions of its own resolvers.
/// </para>
/// <para>
/// 401 is reserved for a request that really is unauthenticated. Clients renew their session and
/// send the request again on 401, which would only repeat a refusal of an authenticated caller.
/// </para>
/// </remarks>
public sealed class GraphQLErrorProblemMiddleware(RequestDelegate next, ILogger<GraphQLErrorProblemMiddleware> logger)
{
    /// <summary>Problem-details extension carrying the GraphQL error code, when the error had one.</summary>
    public const string CodeExtension = "code";

    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (GraphQLException ex)
        {
            if (ctx.Response.HasStarted)
                throw;

            var error = ex.Errors.Count > 0 ? ex.Errors[0] : null;
            var code = error?.Code;
            var message = error?.Message ?? ex.Message;
            var status = MapStatus(code, message, ctx.User.Identity?.IsAuthenticated == true);

            logger.LogInformation(
                "GraphQL service error on {Method} {Path} answered {Status}: {Code} {Message}",
                ctx.Request.Method, ctx.Request.Path, status, code ?? "(no code)", message);

            ctx.Response.Clear();
            ctx.Response.StatusCode = status;

            var problem = new ProblemDetails
            {
                Status = status,
                Title = TitleFor(status),
                Detail = DetailFor(status, message)
            };
            if (code is not null)
                problem.Extensions[CodeExtension] = code;

            await ctx.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
        }
    }

    /// <summary>
    /// The HTTP status a GraphQL service error stands for.
    /// </summary>
    /// <remarks>
    /// Coded errors map by their code. Most service errors carry no code, only a message written
    /// for the caller ("Repository name is required.", "Repository not found."): those are input
    /// the caller can correct, so 400, or 404 when they say something was not found. Nothing maps
    /// to a retryable 5xx: the only 5xx is 501 for an operation the server does not implement,
    /// which the CLI does not retry.
    /// </remarks>
    internal static int MapStatus(string? code, string? message, bool isAuthenticated)
        => code switch
        {
            "FORBIDDEN" or "UNAUTHORIZED" => StatusCodes.Status403Forbidden,
            "UNAUTHENTICATED" => isAuthenticated ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized,
            "NOT_FOUND" => StatusCodes.Status404NotFound,
            "CONFLICT" => StatusCodes.Status409Conflict,
            "VALIDATION" or "TENANT_CONTEXT_MISSING" => StatusCodes.Status400BadRequest,
            "NOT_IMPLEMENTED" => StatusCodes.Status501NotImplemented,
            _ when message?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true => StatusCodes.Status404NotFound,
            _ when code is null && message == "No user context." && !isAuthenticated => StatusCodes.Status401Unauthorized,
            _ => StatusCodes.Status400BadRequest
        };

    private static string TitleFor(int status) => status switch
    {
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "Not Found",
        StatusCodes.Status409Conflict => "Conflict",
        StatusCodes.Status501NotImplemented => "Not Implemented",
        _ => "Bad Request"
    };

    private static string? DetailFor(int status, string? message)
    {
        // The services' refusal text is a bare "Forbidden."; say what it means for the caller.
        if (status == StatusCodes.Status403Forbidden && (string.IsNullOrWhiteSpace(message) || message.TrimEnd('.') is "Forbidden" or "Unauthorized"))
            return "The caller is authenticated but lacks the permission this operation requires.";

        return string.IsNullOrWhiteSpace(message) ? null : message;
    }
}
