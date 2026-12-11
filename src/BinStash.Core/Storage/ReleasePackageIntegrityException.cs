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

namespace BinStash.Core.Storage;

/// <summary>
/// A stored release definition (<c>.rdef</c>) does not hash to the content address it is
/// stored under — and which the release row records as its checksum. The file is corrupt (bit
/// rot, a torn or foreign write); its bytes must not be interpreted, because almost any
/// single-bit change still decodes into a plausible but different release.
/// Also raised (see <see cref="Missing"/>) when the definition a release row names is not in the
/// store at all: equally a server-side data loss, and equally in need of a restore.
/// </summary>
public sealed class ReleasePackageIntegrityException : IOException
{
    public ReleasePackageIntegrityException(string expectedHash, string actualHash, string path)
        : base($"Release definition {expectedHash} is corrupt: its content hashes to {actualHash} " +
               $"('{path}'). The release that references it cannot be served or walked until the " +
               "file is restored from a backup.")
    {
        ExpectedHash = expectedHash;
        ActualHash = actualHash;
    }

    private ReleasePackageIntegrityException(string expectedHash, string? releaseId, string message, Exception? inner)
        : base(message, inner)
    {
        ExpectedHash = expectedHash;
        ReleaseId = releaseId;
    }

    /// <summary>
    /// The release row names a definition that is not in the store. Thrown by the readers that
    /// know the release (the store itself reports a missing file as <see cref="FileNotFoundException"/>).
    /// </summary>
    public static ReleasePackageIntegrityException Missing(string expectedHash, string? releaseId, Exception? inner = null)
        => new(expectedHash, releaseId,
            $"Release definition {expectedHash}{(releaseId is null ? "" : $" of release {releaseId}")} is missing from the chunk store. " +
            "The release cannot be served until the file is restored from a backup.",
            inner);

    /// <summary>The content address the release row records (BLAKE3 of the original bytes).</summary>
    public string ExpectedHash { get; }

    /// <summary>BLAKE3 of the bytes actually on disk; <c>null</c> when the file is missing.</summary>
    public string? ActualHash { get; }

    /// <summary>Whether the definition is missing rather than corrupt.</summary>
    public bool IsMissing => ActualHash is null;

    /// <summary>The release the definition belongs to, when the reader knew it.</summary>
    public string? ReleaseId { get; }
}
