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

using BinStash.Core.Storage;
using Microsoft.AspNetCore.Mvc;

namespace BinStash.Server.Middlewares;

/// <summary>
/// Turns a corrupt release definition into a clear, logged error response instead of an
/// anonymous 500.
/// </summary>
/// <remarks>
/// The check itself happens in the store, on every read of a <c>.rdef</c>, so whichever endpoint
/// reads one is covered without knowing about it. A corrupt definition is a server-side data
/// problem, not a client mistake, so the status stays 500 — but the body names the definition,
/// and the log line names the request (which carries the release id) at error level, which is
/// what an operator needs to find the release and restore its file.
/// </remarks>
public sealed class ReleaseIntegrityErrorMiddleware(RequestDelegate next, ILogger<ReleaseIntegrityErrorMiddleware> logger)
{
    /// <summary>Problem-details extension naming the kind of integrity failure.</summary>
    public const string IntegrityCodeExtension = "integrityError";

    /// <summary><see cref="IntegrityCodeExtension"/> for a release definition that fails its hash check.</summary>
    public const string CorruptCode = "release-definition-corrupt";

    /// <summary><see cref="IntegrityCodeExtension"/> for a release definition missing from the store.</summary>
    public const string MissingCode = "release-definition-missing";

    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (ReleasePackageIntegrityException ex)
        {
            // The release endpoints address a release as {id}; name it when the route has one,
            // unless the reader named the release itself (a diff base, for instance).
            var releaseId = ex.ReleaseId ?? ctx.GetRouteValue("id")?.ToString();
            var subject = releaseId is null ? "this release" : $"release {releaseId}";

            if (ex.IsMissing)
            {
                logger.LogError(ex,
                    "Release definition missing for {Subject} ({Method} {Path}): definition {ExpectedHash} is not in the chunk store",
                    subject, ctx.Request.Method, ctx.Request.Path, ex.ExpectedHash);
            }
            else
            {
                logger.LogError(ex,
                    "Release definition integrity check failed for {Subject} ({Method} {Path}): definition {ExpectedHash} hashes to {ActualHash}",
                    subject, ctx.Request.Method, ctx.Request.Path, ex.ExpectedHash, ex.ActualHash);
            }

            if (ctx.Response.HasStarted)
                throw;

            ctx.Response.Clear();
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = ex.IsMissing ? "Release definition is missing" : "Release definition is corrupt",
                Detail = ex.IsMissing
                    ? $"The stored definition of {subject} ({ex.ExpectedHash}) is missing from the chunk store. " +
                      "No content was served. An administrator must restore the file from a backup."
                    : $"The stored definition of {subject} ({ex.ExpectedHash}) failed its integrity check " +
                      "and was not used. No content was served. An administrator must restore the file from a backup."
            };

            // Machine-readable, for clients that want to say more than the status code.
            problem.Extensions[IntegrityCodeExtension] = ex.IsMissing ? MissingCode : CorruptCode;
            problem.Extensions["releaseId"] = releaseId;
            problem.Extensions["definitionHash"] = ex.ExpectedHash;

            await ctx.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
        }
    }
}
