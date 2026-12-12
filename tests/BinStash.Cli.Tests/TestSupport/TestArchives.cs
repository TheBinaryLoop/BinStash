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
using BinStash.Core.Compression;
using ZstdNet;

namespace BinStash.Cli.Tests.TestSupport;

/// <summary>Release download archives (<c>.tar.zst</c>) in the format the server writes.</summary>
internal static class TestArchives
{
    public static Hash32 HashOf(byte[] data) => new(Blake3.Hasher.Hash(data).AsSpan());

    public static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// An archive holding <paramref name="files"/>, each declaring <c>DeclaredHash</c> (the real
    /// hash unless a test wants a mismatch), with legacy sidecars as the server writes them.
    /// </summary>
    public static async Task<byte[]> BuildAsync(params (string Name, byte[] Content, Hash32? DeclaredHash)[] files)
    {
        var paths = ReleaseArchiveFormat.NewPathSet(files.Select(f => f.Name));
        using var ms = new MemoryStream();
        await using (var compressor = new CompressionStream(ms))
        await using (var tar = new TarWriter(compressor))
        {
            foreach (var (name, content, declared) in files)
            {
                var hash = declared ?? HashOf(content);
                await tar.WriteFileAsync(name, content, extendedAttributes: ReleaseArchiveFormat.FileAttributes(hash));
                if (ReleaseArchiveFormat.CanWriteSidecar(name, paths))
                    await tar.WriteFileAsync(name + ReleaseArchiveFormat.SidecarSuffix, hash.GetBytes(), extendedAttributes: ReleaseArchiveFormat.SidecarAttributes(name));
            }
        }

        return ms.ToArray();
    }
}
