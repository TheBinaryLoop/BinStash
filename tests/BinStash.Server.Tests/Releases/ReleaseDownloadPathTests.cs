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

using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Serialization;
using BinStash.Server.Endpoints;
using FluentAssertions;

namespace BinStash.Server.Tests.Releases;

/// <summary>
/// A downloaded release must unpack into the layout it was published from. Files that sat in the
/// root folder belong to the default component and must come back at the root, not nested under
/// a folder named after the file or after the component.
/// </summary>
public class ReleaseDownloadPathTests
{
    private static readonly string[] PublishedPaths =
    [
        "readme.txt",
        "LICENSE",
        "app/app.exe",
        "app/sub/config.json",
        "app/bundle.zip",
        "Default/x.txt"
    ];

    private static async Task<ReleasePackage> StoredPackageAsync()
    {
        var package = new ReleasePackage
        {
            Version = "1.0",
            ReleaseId = "r",
            RepoId = "repo",
            CreatedAt = DateTimeOffset.UtcNow,
            OutputArtifacts = PublishedPaths
                .Select((path, i) => new OutputArtifact
                {
                    Path = path,
                    // What the CLI puts in memory; the format does not keep it and derives it again.
                    ComponentName = path.Contains('/') ? path.Split('/')[0] : ReleaseComponents.DefaultName,
                    Kind = OutputArtifactKind.File,
                    RequiresBytePerfectReconstruction = true,
                    Backing = new OpaqueBlobBacking { ContentHash = HashOf(i), Length = i }
                })
                .ToList()
        };

        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(package, cancellationToken: TestContext.Current.CancellationToken);
        return (await ReleasePackageSerializer.DeserializeAsync(bytes, TestContext.Current.CancellationToken)).Package;
    }

    private static List<string> ArchivePaths(ReleasePackage package, string? component)
        => ReleaseEndpoints.ResolveDownloadArtifacts(package, component, null)
            .Select(x => ReleaseEndpoints.ToArchivePath(x.ComponentName, x.RelativePath, component))
            .ToList();

    [Fact]
    public async Task A_whole_release_download_restores_every_file_at_its_published_path()
    {
        var package = await StoredPackageAsync();

        ArchivePaths(package, component: null).Should().BeEquivalentTo(PublishedPaths);
    }

    [Fact]
    public async Task Root_files_read_back_as_the_default_component()
    {
        var package = await StoredPackageAsync();

        package.OutputArtifacts.Where(x => !x.Path.Contains('/'))
            .Should().OnlyContain(x => x.ComponentName == ReleaseComponents.DefaultName);
    }

    [Fact]
    public async Task A_default_component_download_keeps_root_relative_paths()
    {
        var package = await StoredPackageAsync();

        // A top-level folder named "default" shares the component with the root files; each file
        // keeps its own root-relative path, so nothing collides or moves.
        ArchivePaths(package, component: "default").Should().BeEquivalentTo("readme.txt", "LICENSE", "Default/x.txt");
    }

    [Fact]
    public async Task A_named_component_download_is_relative_to_the_component_as_before()
    {
        var package = await StoredPackageAsync();

        ArchivePaths(package, component: "app").Should().BeEquivalentTo("app.exe", "sub/config.json", "bundle.zip");
    }

    private static Hash32 HashOf(int i)
    {
        var bytes = new byte[32];
        bytes[0] = (byte)(i + 1);
        return new Hash32(bytes);
    }
}
