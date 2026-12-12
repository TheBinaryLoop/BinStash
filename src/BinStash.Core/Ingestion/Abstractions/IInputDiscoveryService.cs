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

using BinStash.Contracts.Release;
using BinStash.Core.Ingestion.Models;

namespace BinStash.Core.Ingestion.Abstractions;

public interface IInputDiscoveryService
{
    IReadOnlyList<InputItem> DiscoverFiles(string rootFolder, IReadOnlyDictionary<string, Component> componentMap);

    /// <summary>
    /// Like <see cref="DiscoverFiles(string, IReadOnlyDictionary{string, Component})"/>; with
    /// <paramref name="includeRootFiles"/> the files sitting directly in <paramref name="rootFolder"/>
    /// are added to the default component (<see cref="ReleaseComponents.DefaultName"/>) under their
    /// bare file name, so they are restored at the root of the installed release.
    /// </summary>
    IReadOnlyList<InputItem> DiscoverFiles(string rootFolder, IReadOnlyDictionary<string, Component> componentMap, bool includeRootFiles);
}