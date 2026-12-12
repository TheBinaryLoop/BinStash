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
using System.Net.Http.Headers;
using System.Text;
using BinStash.Cli.Clients;
using BinStash.Core.Storage;
using FluentAssertions;
using static BinStash.Cli.Tests.TestSupport.TestArchives;

namespace BinStash.Cli.Tests.Clients;

/// <summary>
/// <see cref="BinStashApiClient.DownloadReleaseAsync"/>: written to a <c>.partial</c> side file,
/// verified, and only then moved into place — and a server error comes back in the server's words.
/// </summary>
public sealed class ReleaseDownloadClientTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-cli-tests", Guid.NewGuid().ToString("N"));

    public ReleaseDownloadClientTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private static HttpResponseMessage Archive(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zstd");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string json, string contentType = "application/problem+json")
        => new(status) { Content = new StringContent(json, Encoding.UTF8, contentType) };

    private static BinStashApiClient Client(HttpMessageHandler handler) => new("http://binstash.test/api/", handler);

    private Task<IReadOnlyList<BinStash.Core.Compression.VerifiedArchiveFile>?> DownloadAsync(BinStashApiClient client, string path)
        => client.DownloadReleaseAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), path);

    [Fact]
    public async Task A_download_over_a_longer_existing_file_leaves_no_tail_of_it()
    {
        var archive = await BuildAsync(("a.bin", RandomBytes(100), null));
        var path = Path.Combine(_root, "1.0.tar.zst");
        await File.WriteAllBytesAsync(path, RandomBytes(archive.Length * 3), Ct);

        var verified = await DownloadAsync(Client(new StubHandler(() => Archive(archive))), path);

        verified.Should().ContainSingle();
        (await File.ReadAllBytesAsync(path, Ct)).Should().Equal(archive, "File.OpenWrite used to keep the old file's tail");
        File.Exists(path + ".partial").Should().BeFalse();
    }

    [Fact]
    public async Task An_archive_that_fails_verification_is_discarded_and_nothing_replaces_the_target()
    {
        var content = RandomBytes(100);
        var archive = await BuildAsync(("a.bin", content, HashOf(RandomBytes(100))));
        var path = Path.Combine(_root, "1.0.tar.zst");
        var previous = RandomBytes(50);
        await File.WriteAllBytesAsync(path, previous, Ct);

        var act = () => DownloadAsync(Client(new StubHandler(() => Archive(archive))), path);

        await act.Should().ThrowAsync<ContentIntegrityException>();
        File.Exists(path + ".partial").Should().BeFalse("the side file of a failed download is removed");
        (await File.ReadAllBytesAsync(path, Ct)).Should().Equal(previous, "a failed download never takes the target's place");
    }

    [Fact]
    public async Task A_truncated_transfer_is_discarded()
    {
        var archive = await BuildAsync(("a.bin", RandomBytes(5000), null));
        var path = Path.Combine(_root, "1.0.tar.zst");

        var act = () => DownloadAsync(Client(new StubHandler(() => Archive(archive[..(archive.Length / 2)]))), path);

        await act.Should().ThrowAsync<Exception>();
        File.Exists(path).Should().BeFalse();
        File.Exists(path + ".partial").Should().BeFalse();
    }

    [Fact]
    public async Task A_server_integrity_problem_is_reported_in_the_servers_words()
    {
        var handler = new StubHandler(() => Problem(HttpStatusCode.InternalServerError,
            """{"title":"Release definition is corrupt","detail":"The stored definition of release 42 (abc) failed its integrity check.","status":500,"integrityError":"release-definition-corrupt"}"""));
        var path = Path.Combine(_root, "1.0.tar.zst");

        var act = () => DownloadAsync(Client(handler), path);

        var ex = (await act.Should().ThrowAsync<BinStashApiException>()).Which;
        ex.IsIntegrityFailure.Should().BeTrue();
        ex.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        ex.Message.Should().Contain("Release definition is corrupt").And.Contain("release 42").And.Contain("administrator");
        File.Exists(path).Should().BeFalse();
    }
}
