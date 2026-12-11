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

using System.Reflection;
using BinStash.Contracts.Release;
using BinStash.Core.Serialization;
using FluentAssertions;

namespace BinStash.Serializers.Tests;

/// <summary>
/// The integrity of a stored release definition rests on its content address: the store names
/// every <c>.rdef</c> by BLAKE3 of its bytes, the release row records the same value, and the
/// store re-hashes on every read. These specs pin the two format-side facts that scheme needs —
/// it deliberately does not change the binary format, so no format version or snapshot moves.
/// </summary>
public class ReleasePackageContentAddressSpecs
{
    private const string LegacyFileName = "30af241bade9f2d1ca1ceb7d1311dc18de39bab337dcc54372f032586d120ae9.rdef";

    private static byte[] LegacyBytes()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().First(x => x.EndsWith(LegacyFileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Blake3Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(Blake3.Hasher.Hash(data).AsSpan());

    // Note: the fixture's file name is NOT the hash of its current bytes. It was a server-stored
    // definition (format v2) when first committed, then re-encoded in place (format v3) under the
    // same name. The store-level check that a server-stored file verifies under its name uses the
    // original bytes: BinStash.Server.Tests/TestData/StoredByOlderServer.

    [Fact]
    public async Task A_legacy_format_definition_still_decodes()
    {
        var bytes = LegacyBytes();

        var (package, metrics) = await ReleasePackageSerializer.DeserializeAsync(bytes, TestContext.Current.CancellationToken);

        metrics.FormatVersion.Should().BeLessThan(ReleasePackageSerializer.Version,
            "this fixture exists to prove an older on-disk format stays readable");
        package.OutputArtifacts.Should().NotBeEmpty();
        package.OutputArtifacts.Should().OnlyContain(a => a.Backing is OpaqueBlobBacking && ((OpaqueBlobBacking)a.Backing).ContentHash != null);
    }

    [Fact]
    public async Task Every_single_bit_flip_changes_the_content_address()
    {
        // The parser alone cannot be relied on: the data-integrity audit (E8) found most single
        // bit flips decode into a different, valid-looking release. Detection therefore comes
        // from the hash, and this is the property it needs — exhaustively, for a real definition.
        var (original, _) = await ReleasePackageSerializer.SerializeAsync(new ReleasePackage
        {
            Version = "1.0.0",
            ReleaseId = "rel",
            RepoId = "repo",
            OutputArtifacts =
            [
                new OutputArtifact
                {
                    Path = "bin/app.dll",
                    ComponentName = "bin",
                    Kind = OutputArtifactKind.File,
                    RequiresBytePerfectReconstruction = true,
                    Backing = new OpaqueBlobBacking { ContentHash = new(new byte[32]), Length = 42 }
                }
            ]
        }, cancellationToken: TestContext.Current.CancellationToken);

        var address = Blake3Hex(original);
        var mutated = (byte[])original.Clone();

        for (var bit = 0; bit < original.Length * 8; bit++)
        {
            mutated[bit / 8] ^= (byte)(1 << (bit % 8));
            Blake3Hex(mutated).Should().NotBe(address, $"flipping bit {bit} must be visible");
            mutated[bit / 8] ^= (byte)(1 << (bit % 8));
        }
    }
}
