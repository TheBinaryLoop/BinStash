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

namespace BinStash.Server.Configuration;

/// <summary>
/// Limits for the chunk-store verify job. Bind to the <c>ChunkStoreVerify</c> section.
/// </summary>
/// <remarks>
/// The verify job removes the catalogue row of every object a re-read proves missing or damaged, so
/// the next publish uploads it again. Real damage is rare and local; a run that would remove a large
/// number of rows almost always means the storage is not what it should be (an unmounted volume, a
/// wrong or swapped path) rather than that the data rotted. Above these limits the job removes no
/// rows at all and fails, asking the operator to check the storage first.
/// </remarks>
public sealed class ChunkStoreVerifySettings
{
    public const string SectionName = "ChunkStoreVerify";

    /// <summary>
    /// Most catalogue rows one run may remove. 0 means the job never removes rows (it only reports).
    /// </summary>
    public int MaxCatalogueRowsRemovedPerRun { get; set; } = 1000;

    /// <summary>
    /// Largest share of the verified pack entries whose rows one run may remove (0.01 = 1 %). Only
    /// applied above <see cref="FractionLimitAppliesAbove"/> objects, so that a small store can still
    /// repair a single damaged object.
    /// </summary>
    public double MaxCatalogueRowsRemovedFraction { get; set; } = 0.01;

    /// <summary>How many removals a run may always make before <see cref="MaxCatalogueRowsRemovedFraction"/> applies.</summary>
    public int FractionLimitAppliesAbove { get; set; } = 50;
}