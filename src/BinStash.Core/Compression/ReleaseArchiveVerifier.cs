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

using System.Formats.Tar;
using BinStash.Contracts.Hashing;
using BinStash.Core.Storage;
using ZstdNet;

namespace BinStash.Core.Compression;

/// <summary>A file in a verified release archive, and the content hash it was verified against.</summary>
public readonly record struct VerifiedArchiveFile(string Name, long Length, Hash32 Hash);

/// <summary>
/// Verifies a downloaded release archive (<c>.tar.zst</c>) against the content hashes the server
/// ships inside it. See <see cref="ReleaseArchiveFormat"/> for how they are carried.
/// </summary>
/// <remarks>
/// A file carrying the pax content-hash attribute is checked against it. A file without one comes
/// from an older server and is paired with the legacy <c>&lt;name&gt;.hash</c> entry that
/// immediately follows it — paired by that order rather than by name lookup, because a release may
/// itself contain a file called <c>x.hash</c> next to <c>x</c>.
/// </remarks>
public static class ReleaseArchiveVerifier
{
    private const string SidecarSuffix = ReleaseArchiveFormat.SidecarSuffix;
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// Reads the whole archive, hashing every file and comparing it with its declared hash.
    /// </summary>
    /// <returns>Every verified file, in archive order. Legacy sidecar entries are not listed.</returns>
    /// <exception cref="ContentIntegrityException">A file does not match its declared hash.</exception>
    /// <exception cref="InvalidDataException">A file has no declared hash, or the archive is malformed.</exception>
    public static async Task<IReadOnlyList<VerifiedArchiveFile>> VerifyArchiveAsync(Stream compressedArchive, CancellationToken ct = default)
    {
        var verified = new List<VerifiedArchiveFile>();
        var hashByName = new Dictionary<string, Hash32>(StringComparer.Ordinal);

        await using var decompressor = new DecompressionStream(compressedArchive);
        await using var reader = new TarReader(decompressor, leaveOpen: true);

        (string Name, long Length, Hash32 Hash)? pending = null;
        var buffer = new byte[BufferSize];

        while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;

            var attributes = (entry as PaxTarEntry)?.ExtendedAttributes;

            // A legacy sidecar the current server still writes for older clients. Not release
            // content; checked for consistency only, since it lands on disk next to the file.
            if (attributes is not null && attributes.TryGetValue(ReleaseArchiveFormat.SidecarForAttribute, out var sidecarFor))
            {
                if (pending is { } unpairedBeforeSidecar)
                    throw MissingHash(unpairedBeforeSidecar.Name);

                // Looked up by name, falling back to the file written just before it: the server
                // writes a sidecar directly after its file, and a name that the tar header could
                // not hold verbatim may not round-trip identically.
                Hash32? ownerHash = hashByName.TryGetValue(sidecarFor, out var byName)
                    ? byName
                    : verified.Count > 0 ? verified[^1].Hash : null;

                if (entry.Length != Hash32.Size
                    || ownerHash is null
                    || await ReadSidecarAsync(entry, ct).ConfigureAwait(false) != ownerHash.Value)
                {
                    throw new InvalidDataException($"Hash entry '{entry.Name}' does not match the file '{sidecarFor}' it belongs to.");
                }

                continue;
            }

            // Current format: the hash travels with the entry.
            if (attributes is not null && attributes.TryGetValue(ReleaseArchiveFormat.ContentHashAttribute, out var declaredHex))
            {
                if (pending is { } unpairedBeforeFile)
                    throw MissingHash(unpairedBeforeFile.Name);

                Hash32 declared;
                try
                {
                    declared = new Hash32(Convert.FromHexString(declaredHex));
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    throw new InvalidDataException($"File '{entry.Name}' carries a malformed content hash '{declaredHex}'.", ex);
                }

                var (actual, actualLength) = await HashEntryAsync(entry, buffer, ct).ConfigureAwait(false);
                if (actual != declared)
                    throw Mismatch(entry.Name, actual, declared);

                verified.Add(new VerifiedArchiveFile(entry.Name, actualLength, declared));
                hashByName[entry.Name] = declared;
                continue;
            }

            // Legacy format: the entry right after a file is its sidecar.
            if (pending is { } file && entry.Name == file.Name + SidecarSuffix && entry.Length == Hash32.Size)
            {
                var expected = await ReadSidecarAsync(entry, ct).ConfigureAwait(false);
                if (expected != file.Hash)
                    throw Mismatch(file.Name, file.Hash, expected);

                verified.Add(new VerifiedArchiveFile(file.Name, file.Length, expected));
                hashByName[file.Name] = expected;
                pending = null;
                continue;
            }

            if (pending is { } unpaired)
                throw MissingHash(unpaired.Name);

            var (hash, length) = await HashEntryAsync(entry, buffer, ct).ConfigureAwait(false);
            pending = (entry.Name, length, hash);
        }

        if (pending is { } last)
            throw MissingHash(last.Name);

        return verified;
    }

    private static ContentIntegrityException Mismatch(string name, Hash32 actual, Hash32 declared)
        => new(ContentObjectKind.File, declared, actual,
            $"Downloaded file '{name}' failed verification: its content hashes to {actual.ToHexString()}, " +
            $"but the server declared {declared.ToHexString()}.");

    /// <summary>
    /// Re-hashes files extracted from a verified archive, catching anything that went wrong
    /// between the archive and the disk.
    /// </summary>
    /// <remarks>
    /// Where an archive holds the same name twice, the later entry is what extraction leaves on
    /// disk, so only the last occurrence of each name is checked.
    /// </remarks>
    /// <exception cref="ContentIntegrityException">An extracted file does not match.</exception>
    public static async Task VerifyExtractedFilesAsync(string rootDirectory, IReadOnlyList<VerifiedArchiveFile> files, CancellationToken ct = default)
    {
        var lastByName = new Dictionary<string, VerifiedArchiveFile>(StringComparer.Ordinal);
        foreach (var file in files)
            lastByName[file.Name] = file;

        var buffer = new byte[BufferSize];
        foreach (var file in lastByName.Values)
        {
            var path = Path.Combine(rootDirectory, file.Name);
            if (!File.Exists(path))
            {
                throw new ContentIntegrityException(ContentObjectKind.File, file.Hash, null,
                    $"Extracted file '{path}' is missing.");
            }

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var (actual, length) = await HashStreamAsync(fs, buffer, ct).ConfigureAwait(false);
            if (length != file.Length || actual != file.Hash)
            {
                throw new ContentIntegrityException(ContentObjectKind.File, file.Hash, actual,
                    $"Extracted file '{path}' failed verification: {length} bytes hashing to {actual.ToHexString()}, " +
                    $"expected {file.Length} bytes hashing to {file.Hash.ToHexString()}.");
            }
        }
    }

    private static InvalidDataException MissingHash(string name)
        => new($"Downloaded file '{name}' carries no content hash (neither a pax attribute nor a '{name}{SidecarSuffix}' entry after it), so it cannot be verified.");

    private static async Task<Hash32> ReadSidecarAsync(TarEntry entry, CancellationToken ct)
    {
        var bytes = new byte[Hash32.Size];
        if (entry.DataStream is null)
            throw new InvalidDataException($"Hash entry '{entry.Name}' has no data.");

        await entry.DataStream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return new Hash32(bytes);
    }

    private static async Task<(Hash32 Hash, long Length)> HashEntryAsync(TarEntry entry, byte[] buffer, CancellationToken ct)
    {
        if (entry.DataStream is null)
            return (EmptyHash, 0);

        return await HashStreamAsync(entry.DataStream, buffer, ct).ConfigureAwait(false);
    }

    private static async Task<(Hash32 Hash, long Length)> HashStreamAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        // Not a `using` declaration: the hasher is a struct, and a using local is read-only.
        var hasher = Blake3.Hasher.New();
        try
        {
            long length = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                hasher.Update(buffer.AsSpan(0, read));
                length += read;
            }

            return (new Hash32(hasher.Finalize().AsSpan()), length);
        }
        finally
        {
            hasher.Dispose();
        }
    }

    private static readonly Hash32 EmptyHash = new(Blake3.Hasher.Hash([]).AsSpan());
}
