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

using BinStash.Contracts.Hashing;

namespace BinStash.Core.Compression;

/// <summary>
/// How a release download (<c>.tar.zst</c>) carries the content hash of each file, shared by the
/// server that writes it and the CLI that verifies it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Current format.</b> Every file entry is preceded by a POSIX pax extended header with the
/// attribute <see cref="ContentHashAttribute"/> = the file's BLAKE3 hash in hex. Pax attributes are
/// not files: they cannot collide with anything in the release, and extractors that do not know
/// the vendor key ignore it.
/// </para>
/// <para>
/// <b>Legacy sidecars.</b> Older servers wrote the hash as a separate entry
/// <c>&lt;file&gt;.hash</c> (32 raw bytes) directly after each file, and older installs may rely on
/// those files existing. The server still writes them, marked with
/// <see cref="SidecarForAttribute"/> so a current CLI can tell them from release content — except
/// where the release itself contains a file of that name, in which case the sidecar is omitted
/// rather than written as a second entry that would overwrite (or be overwritten by) the real file
/// on extraction. A current CLI verifies archives from older servers by pairing each file with the
/// <c>.hash</c> entry that immediately follows it.
/// </para>
/// <para>
/// <b>Diff archives</b> (a download with <c>diffReleaseId</c>) hold <c>delta-manifest.json</c>,
/// <c>chunks/&lt;hash&gt;</c> and <c>files/&lt;hash&gt;</c> entries. Each carries
/// <see cref="ContentHashAttribute"/> as well — for a chunk or file entry it equals the hash in its
/// name — so the same verifier checks them. They have no legacy sidecars.
/// </para>
/// <para>
/// <b>Long and non-ASCII paths</b> travel as the standard pax <c>path</c> attribute; the ustar
/// header then holds an ASCII stand-in (see <see cref="TarWriter"/>).
/// </para>
/// </remarks>
public static class ReleaseArchiveFormat
{
    /// <summary>Pax attribute on a file entry: the file's BLAKE3 content hash, lowercase hex.</summary>
    public const string ContentHashAttribute = "BINSTASH.blake3";

    /// <summary>Pax attribute on a legacy sidecar entry: the archive path of the file it belongs to.</summary>
    public const string SidecarForAttribute = "BINSTASH.sidecar-for";

    /// <summary>Name suffix of a legacy hash sidecar entry.</summary>
    public const string SidecarSuffix = ".hash";

    /// <summary>The pax attributes for a file entry.</summary>
    public static IReadOnlyDictionary<string, string> FileAttributes(Hash32 contentHash)
        => new Dictionary<string, string> { [ContentHashAttribute] = contentHash.ToHexString() };

    /// <summary>The pax attributes for the legacy sidecar of the file at <paramref name="archivePath"/>.</summary>
    public static IReadOnlyDictionary<string, string> SidecarAttributes(string archivePath)
        => new Dictionary<string, string> { [SidecarForAttribute] = archivePath };

    /// <summary>
    /// Whether the legacy sidecar for <paramref name="archivePath"/> may be written: not when the
    /// archive also holds a file at the sidecar's path. Compared case-insensitively, because on
    /// Windows the two would land on the same file.
    /// </summary>
    public static bool CanWriteSidecar(string archivePath, IReadOnlySet<string> archiveFilePaths)
        => !archiveFilePaths.Contains(archivePath + SidecarSuffix);

    /// <summary>A set suitable for <see cref="CanWriteSidecar"/>.</summary>
    public static HashSet<string> NewPathSet(IEnumerable<string> archiveFilePaths)
        => new(archiveFilePaths, StringComparer.OrdinalIgnoreCase);
}
