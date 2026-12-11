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

using BinStash.Cli.Commands;
using BinStash.Cli.Tests.TestSupport;
using CliFx.Infrastructure;
using FluentAssertions;
using static BinStash.Cli.Tests.TestSupport.TestArchives;

namespace BinStash.Cli.Tests.Commands;

/// <summary>
/// The release commands run end to end — argument parsing, HTTP against a fake server, extraction,
/// exit code — the way a build script runs them. Credentials come from <c>--token</c>, so the
/// user's stored CLI login is never read.
/// </summary>
public sealed class ReleaseCommandTests : IAsyncDisposable
{
    private const string Slug = "acme";
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid RepoId = Guid.NewGuid();
    private static readonly Guid ReleaseId = Guid.NewGuid();

    private readonly FakeBinStashServer _server = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-cli-tests", Guid.NewGuid().ToString("N"));

    public ReleaseCommandTests()
    {
        Directory.CreateDirectory(_root);
        _server.Json("/api/tenants", $$"""[{"tenantId":"{{TenantId}}","name":"Acme","slug":"{{Slug}}","joinedAt":"2026-01-01T00:00:00Z","role":"Owner"}]""");
        _server.Json($"/api/tenants/{TenantId}/repositories", $$"""[{"id":"{{RepoId}}","name":"app","storageClass":"standard"}]""");
        _server.Json($"/api/tenants/{TenantId}/repositories/{RepoId}/releases", $$"""[{"id":"{{ReleaseId}}","version":"1.0.0","createdAt":"2026-01-01T00:00:00Z"}]""");
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* temp dir */ }
    }

    private string DownloadPath => $"/api/tenants/{TenantId}/repositories/{RepoId}/releases/{ReleaseId}/download";

    private string Target => Path.Combine(_root, "target");

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.BuildApplication(console).RunAsync(
            [.. args, "--url", _server.Url, "--tenant", Slug, "--token", "test-token"],
            new Dictionary<string, string>());
        return (exitCode, console.ReadOutputString(), console.ReadErrorString());
    }

    // ---------------------------------------------------------------------------------------
    // Not found is a failure

    [Theory]
    [InlineData("install")]
    [InlineData("download")]
    public async Task Unknown_repository_exits_non_zero_naming_it(string command)
    {
        var (exitCode, _, error) = await RunAsync("release", command, "-r", "nope", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.NotFound);
        error.Should().Contain("Repository 'nope' not found").And.Contain("app");
    }

    [Theory]
    [InlineData("install")]
    [InlineData("download")]
    public async Task Unknown_release_exits_non_zero_naming_it(string command)
    {
        var (exitCode, _, error) = await RunAsync("release", command, "-r", "app", "-v", "9.9.9", "-f", Target);

        exitCode.Should().Be(CliExitCodes.NotFound);
        error.Should().Contain("Release '9.9.9' not found in repository 'app'");
        Directory.Exists(Target).Should().BeFalse("nothing is created for a release that does not exist");
    }

    [Fact]
    public async Task Release_list_of_an_unknown_repository_exits_non_zero()
    {
        var (exitCode, _, error) = await RunAsync("release", "list", "-r", "nope");

        exitCode.Should().Be(CliExitCodes.NotFound);
        error.Should().Contain("Repository 'nope' not found");
    }

    [Fact]
    public async Task Repository_without_releases_reports_the_release_as_not_found()
    {
        _server.Json($"/api/tenants/{TenantId}/repositories/{RepoId}/releases", "[]");

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.NotFound);
        error.Should().Contain("has no releases");
    }

    [Fact]
    public async Task Unknown_tenant_exits_non_zero()
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.BuildApplication(console).RunAsync(
            ["release", "list", "-r", "app", "--url", _server.Url, "--tenant", "other", "--token", "t"],
            new Dictionary<string, string>());

        exitCode.Should().NotBe(0);
        console.ReadErrorString().Should().Contain("The tenant 'other' does not exist");
    }

    // ---------------------------------------------------------------------------------------
    // Install verifies the archive before and after extracting it

    [Fact]
    public async Task Install_extracts_and_verifies_every_file()
    {
        var a = RandomBytes(3000);
        var b = RandomBytes(10);
        _server.Bytes(DownloadPath, await BuildAsync(("comp/a.bin", a, null), ("comp/sub/b.txt", b, null)));

        var (exitCode, output, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(0, error);
        output.Should().Contain("Verified 2 installed file(s)");
        (await File.ReadAllBytesAsync(Path.Combine(Target, "comp", "a.bin"), TestContext.Current.CancellationToken)).Should().Equal(a);
        (await File.ReadAllBytesAsync(Path.Combine(Target, "comp", "sub", "b.txt"), TestContext.Current.CancellationToken)).Should().Equal(b);
        File.Exists(Path.Combine(Target, "release-id.txt")).Should().BeTrue();
        File.Exists(Path.Combine(Target, "1.0.0.tar.zst")).Should().BeFalse("the downloaded archive is removed after installing");
    }

    [Fact]
    public async Task Install_of_an_archive_that_fails_verification_extracts_nothing_and_exits_with_the_integrity_code()
    {
        var a = RandomBytes(3000);
        _server.Bytes(DownloadPath, await BuildAsync(("comp/a.bin", a, HashOf(RandomBytes(3000)))));

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.IntegrityFailure);
        error.Should().Contain("INTEGRITY ERROR").And.Contain("comp/a.bin");
        File.Exists(Path.Combine(Target, "comp", "a.bin")).Should().BeFalse("nothing is extracted from an archive that failed verification");
        File.Exists(Path.Combine(Target, "release-id.txt")).Should().BeFalse();
        Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Install_with_a_path_over_300_characters_works()
    {
        var name = string.Join('/', Enumerable.Range(0, 20).Select(i => $"segment-{i:00}")) + "/" + new string('f', 120) + ".bin";
        name.Length.Should().BeGreaterThan(300);
        var a = RandomBytes(100);
        _server.Bytes(DownloadPath, await BuildAsync((name, a, null)));

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(0, error);
        (await File.ReadAllBytesAsync(Path.Combine(Target, name), TestContext.Current.CancellationToken)).Should().Equal(a);
    }

    private const string LongDirOne = "x/dir_one_long_name_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/nested_level_two_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string LongDirTwo = "x/dir_two_long_name_cccccccccccccccccccccccccccccccc/nested_level_two_ddddddddddddddddddddddddddddddddddddddddddddddddd";

    /// <summary>
    /// The live E2E failure: two files called same.txt in different directories, each path about
    /// 135 characters — over the 100-byte ustar name, so the header splits it into prefix + name.
    /// Every entry also has a pax header (its content hash), and System.Formats.Tar ignores the
    /// ustar prefix behind one, so both were installed as "same.txt" at the root, one overwriting
    /// the other — and the install still reported success.
    /// </summary>
    [Fact]
    public async Task Install_keeps_same_named_files_in_different_long_directories_apart()
    {
        var one = RandomBytes(700);
        var two = RandomBytes(900);
        var nameOne = $"{LongDirOne}/same.txt";
        var nameTwo = $"{LongDirTwo}/same.txt";
        nameOne.Length.Should().BeInRange(120, 155, "long enough to need the ustar prefix, short enough to be split into it");
        _server.Bytes(DownloadPath, await BuildAsync((nameOne, one, null), (nameTwo, two, null)));

        var (exitCode, output, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(0, error);
        output.Should().Contain("Verified 2 installed file(s)");
        (await File.ReadAllBytesAsync(Path.Combine(Target, nameOne), TestContext.Current.CancellationToken)).Should().Equal(one);
        (await File.ReadAllBytesAsync(Path.Combine(Target, nameTwo), TestContext.Current.CancellationToken)).Should().Equal(two);
        File.Exists(Path.Combine(Target, "same.txt")).Should().BeFalse("nothing may lose its directory");
    }

    public static TheoryData<string> InstallPaths => new()
    {
        // Fits the 100-byte name field as it is.
        "comp/short/file.bin",
        // Over 100 characters, split into ustar prefix + name.
        $"{LongDirOne}/file.bin",
        // Last segment alone over 100 characters: cannot be split.
        "comp/" + new string('n', 140) + ".bin",
        // Over 255 characters in all: cannot be split.
        string.Join('/', Enumerable.Range(0, 12).Select(i => $"directory-level-{i:00}-with-a-long-name")) + "/final.bin",
        // Non-ASCII, short and long.
        "comp/Größe – Übersicht.bin",
        "comp/verzeichnis-mit-einem-langen-namen-ääääääääääää/unterverzeichnis-öööööööööööööööööööö/datei-üüüüüüüüüüüü.bin",
    };

    [Theory]
    [MemberData(nameof(InstallPaths))]
    public async Task Install_puts_every_file_at_its_full_path(string name)
    {
        var content = RandomBytes(400);
        _server.Bytes(DownloadPath, await BuildAsync((name, content, null)));

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(0, error);
        (await File.ReadAllBytesAsync(Path.Combine(Target, name), TestContext.Current.CancellationToken)).Should().Equal(content);
        Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Target, p).Replace('\\', '/'))
            .Should().BeEquivalentTo(name, name + ".hash", "release-id.txt");
    }

    /// <summary>
    /// What a current CLI reads from a server without the fix: the file entry comes out without its
    /// directory, while the sidecar after it still names the full path. That disagreement is a
    /// verification failure (integrity exit code), and nothing is installed.
    /// </summary>
    [Fact]
    public async Task Install_of_an_archive_whose_file_lost_its_directory_fails_verification()
    {
        var content = RandomBytes(300);
        var hash = HashOf(content);
        using var ms = new MemoryStream();
        await using (var compressor = new ZstdNet.CompressionStream(ms))
        await using (var tar = new BinStash.Core.Compression.TarWriter(compressor))
        {
            await tar.WriteFileAsync("same.txt", content, extendedAttributes: BinStash.Core.Compression.ReleaseArchiveFormat.FileAttributes(hash));
            await tar.WriteFileAsync("same.txt.hash", hash.GetBytes(), extendedAttributes: BinStash.Core.Compression.ReleaseArchiveFormat.SidecarAttributes($"{LongDirOne}/same.txt"));
        }
        _server.Bytes(DownloadPath, ms.ToArray());

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.IntegrityFailure);
        error.Should().Contain($"{LongDirOne}/same.txt").And.Contain("wrong place");
        Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------------------
    // A download the server aborts part-way

    private string FailurePath(Guid downloadId) => $"{DownloadPath}/{downloadId}/failure";

    private async Task<byte[]> LargeArchiveAsync() => await BuildAsync(("comp/a.bin", RandomBytes(400_000), null));

    /// <summary>
    /// The server found damaged stored data after streaming had started, so all it could do was cut
    /// the connection. Asked afterwards under the download id it sent, it reports the integrity
    /// failure, and the CLI exits with the integrity code rather than a generic failure.
    /// </summary>
    [Fact]
    public async Task Download_aborted_by_an_integrity_failure_exits_with_the_integrity_code()
    {
        var downloadId = Guid.NewGuid();
        _server.Bytes(DownloadPath, await LargeArchiveAsync(),
            headers: new Dictionary<string, string> { ["X-BinStash-Download-Id"] = downloadId.ToString() }, abortAfterBytes: 100_000);
        _server.Json(FailurePath(downloadId),
            """{"title":"Stored content failed integrity verification","status":500,"detail":"Chunk 1234abcd does not match its content hash.","integrityError":"stored-content-corrupt","objectHash":"1234abcd"}""",
            status: 500, contentType: "application/problem+json");

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.IntegrityFailure, error);
        error.Should().Contain("Stored content failed integrity verification").And.Contain("1234abcd");
        _server.Requests.Should().Contain(FailurePath(downloadId));
        Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories).Should().BeEmpty("a cut transfer leaves nothing behind");
    }

    [Fact]
    public async Task Download_aborted_for_another_reason_exits_with_the_generic_failure_code()
    {
        var downloadId = Guid.NewGuid();
        // No failure recorded: the lookup answers 404.
        _server.Bytes(DownloadPath, await LargeArchiveAsync(),
            headers: new Dictionary<string, string> { ["X-BinStash-Download-Id"] = downloadId.ToString() }, abortAfterBytes: 100_000);

        var (exitCode, _, error) = await RunAsync("release", "download", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("did not complete");
        _server.Requests.Should().Contain(FailurePath(downloadId));
    }

    [Fact]
    public async Task Download_aborted_by_a_server_without_download_ids_exits_with_the_generic_failure_code()
    {
        _server.Bytes(DownloadPath, await LargeArchiveAsync(), abortAfterBytes: 100_000);

        var (exitCode, _, error) = await RunAsync("release", "download", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("did not complete");
        _server.Requests.Should().NotContain(r => r.EndsWith("/failure", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // Server problems are reported in the server's words

    [Fact]
    public async Task Corrupt_release_definition_on_the_server_is_explained_and_exits_with_the_integrity_code()
    {
        _server.Json(DownloadPath,
            $$"""{"title":"Release definition is corrupt","status":500,"detail":"The stored definition of release {{ReleaseId}} (abcdef) failed its integrity check and was not used.","integrityError":"release-definition-corrupt","releaseId":"{{ReleaseId}}","definitionHash":"abcdef"}""",
            status: 500, contentType: "application/problem+json");

        var (exitCode, _, error) = await RunAsync("release", "download", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.IntegrityFailure);
        error.Should().Contain("Release definition is corrupt")
            .And.Contain(ReleaseId.ToString())
            .And.Contain("abcdef")
            .And.Contain("administrator");
        error.Should().NotContain("Response status code does not indicate success");
    }

    [Fact]
    public async Task A_download_the_server_refuses_as_a_bad_request_shows_its_reason()
    {
        // What the server answers for a release with several targets when none is named.
        _server.Json(DownloadPath, "\"This release has 2 variants, so a target must be specified. Available: linux-x64, win-x64.\"",
            status: 400, contentType: "application/json");

        var (exitCode, _, error) = await RunAsync("release", "install", "-r", "app", "-v", "1.0.0", "-f", Target);

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("400").And.Contain("a target must be specified").And.Contain("linux-x64");
    }

    [Fact]
    public async Task A_server_error_on_a_listing_call_shows_the_problem_detail()
    {
        _server.Json($"/api/tenants/{TenantId}/repositories",
            """{"title":"Forbidden","status":403,"detail":"You do not have access to this tenant's repositories."}""",
            status: 403, contentType: "application/problem+json");

        var (exitCode, _, error) = await RunAsync("release", "list", "-r", "app");

        exitCode.Should().Be(CliExitCodes.Failure);
        error.Should().Contain("403").And.Contain("You do not have access");
    }
}
