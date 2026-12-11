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
}
