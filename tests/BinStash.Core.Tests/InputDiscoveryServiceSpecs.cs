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

using BinStash.Contracts.Release;
using BinStash.Core.Ingestion.Execution;
using FluentAssertions;

namespace BinStash.Core.Tests;

public sealed class InputDiscoveryServiceSpecs : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-discovery-" + Guid.NewGuid().ToString("N"));

    public InputDiscoveryServiceSpecs()
    {
        Directory.CreateDirectory(Path.Combine(_root, "app", "sub"));
        File.WriteAllText(Path.Combine(_root, "app", "app.exe"), "exe");
        File.WriteAllText(Path.Combine(_root, "app", "sub", "readme.md"), "readme");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Relative_paths_are_forward_slash_separated_on_every_platform()
    {
        // The release format splits artifact paths on '/' and treats the first segment as the
        // component. A platform separator leaking through ('\' on Windows) made the whole path
        // the component name, so downloads came back nested under a folder named after the file.
        var components = new Dictionary<string, Component>
        {
            ["app"] = new() { Name = "app", Files = new() }
        };

        var items = new InputDiscoveryService().DiscoverFiles(_root, components);

        items.Select(i => i.RelativePath).Should().BeEquivalentTo("app/app.exe", "app/sub/readme.md");
        items.Select(i => i.RelativePathWithinComponent).Should().BeEquivalentTo("app.exe", "sub/readme.md");
        items.Should().OnlyContain(i => i.RelativePath.Split('/')[0] == i.Component.Name);
    }

    private static Dictionary<string, Component> FolderComponents(params string[] folders)
        => folders.ToDictionary(f => f, f => new Component { Name = f, Files = new() }, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Root_files_go_to_the_default_component_under_their_bare_name_next_to_subfolder_components()
    {
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "root");
        File.WriteAllText(Path.Combine(_root, "LICENSE"), "no extension");

        var items = new InputDiscoveryService().DiscoverFiles(_root, FolderComponents("app"), includeRootFiles: true);

        items.Select(i => (i.RelativePath, i.RelativePathWithinComponent, i.Component.Name)).Should().BeEquivalentTo(new[]
        {
            ("app/app.exe", "app.exe", "app"),
            ("app/sub/readme.md", "sub/readme.md", "app"),
            ("LICENSE", "LICENSE", ReleaseComponents.DefaultName),
            ("readme.txt", "readme.txt", ReleaseComponents.DefaultName)
        });
    }

    [Fact]
    public void A_folder_with_only_root_files_and_no_subfolders_is_discovered_whole()
    {
        var flat = Path.Combine(_root, "flat");
        Directory.CreateDirectory(flat);
        File.WriteAllText(Path.Combine(flat, "a.txt"), "a");
        File.WriteAllBytes(Path.Combine(flat, "empty.bin"), []);

        var items = new InputDiscoveryService().DiscoverFiles(flat, FolderComponents(), includeRootFiles: true);

        items.Select(i => i.RelativePath).Should().BeEquivalentTo("a.txt", "empty.bin");
        items.Should().OnlyContain(i => i.Component.Name == ReleaseComponents.DefaultName);
    }

    [Fact]
    public void Without_root_files_requested_discovery_is_unchanged_and_only_covers_the_component_map()
    {
        // A component map is an explicit selection: files outside its folders are not published.
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "root");

        var items = new InputDiscoveryService().DiscoverFiles(_root, FolderComponents("app"));

        items.Select(i => i.RelativePath).Should().BeEquivalentTo("app/app.exe", "app/sub/readme.md");
    }

    [Fact]
    public void A_subfolder_named_default_shares_the_default_component_and_every_file_keeps_its_own_path()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Default"));
        File.WriteAllText(Path.Combine(_root, "Default", "x.txt"), "in folder");
        File.WriteAllText(Path.Combine(_root, "x.txt"), "in root");

        var components = FolderComponents("app", "Default");
        var items = new InputDiscoveryService().DiscoverFiles(_root, components, includeRootFiles: true);

        var defaults = items.Where(i => i.Component.Name.Equals(ReleaseComponents.DefaultName, StringComparison.OrdinalIgnoreCase)).ToList();
        defaults.Select(i => i.RelativePath).Should().BeEquivalentTo("Default/x.txt", "x.txt");
        defaults.Select(i => i.Component).Distinct().Should().ContainSingle("the root files join the folder's component instead of a second one with the same name");
        items.Select(i => i.RelativePath).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_map_entry_covering_the_root_does_not_discover_root_files_twice()
    {
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "root");
        var components = new Dictionary<string, Component> { [""] = new() { Name = "all", Files = new() } };

        var items = new InputDiscoveryService().DiscoverFiles(_root, components, includeRootFiles: true);

        items.Select(i => Path.GetFullPath(i.AbsolutePath)).Should().OnlyHaveUniqueItems();
        items.Should().Contain(i => i.AbsolutePath.EndsWith("readme.txt") && i.Component.Name == "all");
    }
}
