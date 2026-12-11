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

namespace BinStash.Core.Ingestion.Formats.Zip;

public sealed class ZipIngestionOptions
{
    /// <summary>
    /// Stores ZIP archives as extracted members with a semantic recipe instead of byte for byte.
    /// Off by default and must stay off for anything that is uploaded: no reconstruction exists
    /// for the semantic form, the member selection drops directories, empty and large members,
    /// and the download endpoint refuses such artifacts. Every ZIP is therefore stored opaque.
    /// </summary>
    public bool EnableSemanticExtraction { get; init; }
}
