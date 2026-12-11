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
using BinStash.Cli.Clients;
using FluentAssertions;

namespace BinStash.Cli.Tests.Clients;

public class BinStashApiExceptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpResponseMessage Response(HttpStatusCode status, string body, string contentType)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    [Fact]
    public async Task Problem_title_and_detail_make_the_message()
    {
        var ex = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.Conflict, """{"title":"Conflict","detail":"Release '1.0' already has a 'any' variant.","status":409}""", "application/problem+json"),
            ct: Ct);

        ex.Message.Should().Contain("409").And.Contain("Release '1.0' already has a 'any' variant.");
        ex.IsIntegrityFailure.Should().BeFalse();
        ex.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_plain_json_string_body_is_the_detail()
    {
        // What Results.BadRequest("...") and Results.NotFound("...") send.
        var ex = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.NotFound, "\"Release has no 'linux-x64' variant. Available: any.\"", "application/json"), ct: Ct);

        ex.Message.Should().Contain("Release has no 'linux-x64' variant");
    }

    [Theory]
    [InlineData("release-definition-corrupt")]
    [InlineData("release-definition-missing")]
    [InlineData("stored-content-corrupt")]
    public async Task An_integrity_problem_says_the_server_data_is_damaged_and_whom_to_contact(string code)
    {
        var ex = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.InternalServerError,
                $$"""{"title":"Release definition is missing","detail":"The stored definition of release 7 (beef) is missing.","integrityError":"{{code}}"}""",
                "application/problem+json"),
            ct: Ct);

        ex.IsIntegrityFailure.Should().BeTrue();
        ex.IntegrityError.Should().Be(code);
        ex.Message.Should().Contain("damaged or missing").And.Contain("release 7").And.Contain("administrator");
    }

    [Fact]
    public async Task An_html_or_unparseable_body_is_never_echoed()
    {
        var ex = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.BadGateway, "<html><body>at Some.Stack.Frame()</body></html>", "text/html"), ct: Ct);

        ex.Message.Should().Contain("502").And.NotContain("Stack.Frame").And.NotContain("<html>");

        var broken = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.InternalServerError, "{not json", "application/problem+json"), ct: Ct);
        broken.Message.Should().Contain("500");
    }

    [Fact]
    public async Task A_long_detail_is_clipped()
    {
        var ex = await BinStashApiException.FromResponseAsync(
            Response(HttpStatusCode.BadRequest, $$"""{"detail":"{{new string('x', 5000)}}"}""", "application/problem+json"), ct: Ct);

        ex.Message.Length.Should().BeLessThan(1000);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "application/problem+json", true)]
    [InlineData(HttpStatusCode.InternalServerError, "text/plain", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "application/problem+json", false)]
    public void Only_a_deliberate_500_is_exempt_from_retries(HttpStatusCode status, string contentType, bool deliberate)
        => BinStashApiClient.IsDeliberateServerError(Response(status, "{}", contentType)).Should().Be(deliberate);
}
