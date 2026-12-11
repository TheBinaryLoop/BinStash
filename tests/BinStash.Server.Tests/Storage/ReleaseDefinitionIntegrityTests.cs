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

using System.Security.Cryptography;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Durability;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// Release definitions (<c>.rdef</c>) are verified against their content address on every read.
/// The single-bit-flip sweep is the data-integrity audit's experiment E8, inverted: the audit
/// found 367 of 402 flips decoded into a different, valid-looking release without error; every
/// one must now be refused before the parser sees it.
/// </summary>
public sealed class ReleaseDefinitionIntegrityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-rdef-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ObjectStore NewStore() => new(_root, maxOpenHandlers: 8, maxPackSize: 1024 * 1024);

    private string RdefPath(string hash) => Path.Combine(_root, "Releases", hash[..3], hash + ".rdef");

    private static string Blake3Hex(ReadOnlySpan<byte> data) => new Hash32(Blake3.Hasher.Hash(data).AsSpan()).ToHexString();

    private static ReleasePackage ManyArtifacts(int count)
    {
        var artifacts = new List<OutputArtifact>(count);
        for (var i = 0; i < count; i++)
        {
            var h = Blake3.Hasher.Hash(BitConverter.GetBytes(i));
            artifacts.Add(new OutputArtifact
            {
                Path = $"comp{i % 7}/dir{i % 13}/file-{i:D4}.bin",
                ComponentName = $"comp{i % 7}",
                Kind = OutputArtifactKind.File,
                RequiresBytePerfectReconstruction = false,
                Backing = new OpaqueBlobBacking { ContentHash = new Hash32(h.AsSpan()), Length = 1024 + i * 17 }
            });
        }

        return new ReleasePackage
        {
            Version = "1.2.3",
            ReleaseId = "rel",
            RepoId = "repo",
            Notes = "audit",
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            OutputArtifacts = artifacts
        };
    }

    [Fact]
    public async Task E8_every_single_bit_flip_in_a_stored_definition_is_refused_on_read()
    {
        var (original, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(300), cancellationToken: Ct);

        await using var store = NewStore();
        var hash = await store.WriteReleasePackageAsync(original, Ct);
        var path = RdefPath(hash);

        var step = Math.Max(1, original.Length / 400);
        var flips = 0;
        for (var pos = 0; pos < original.Length; pos += step)
        {
            var mutated = (byte[])original.Clone();
            mutated[pos] ^= 0x10;
            await File.WriteAllBytesAsync(path, mutated, Ct);

            var read = () => store.ReadReleasePackageAsync(hash);
            var thrown = await read.Should().ThrowAsync<ReleasePackageIntegrityException>($"a flip at byte {pos} must not be served");
            thrown.Which.ExpectedHash.Should().Be(hash);
            thrown.Which.Message.Should().Contain(hash);
            flips++;
        }

        flips.Should().BeGreaterThan(300, "the sweep must cover the whole file, as E8 did");

        // Restored, it reads again.
        await File.WriteAllBytesAsync(path, original, Ct);
        (await store.ReadReleasePackageAsync(hash)).Should().Equal(original);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    public async Task A_truncated_or_emptied_definition_is_refused_on_read(int bytesToDrop)
    {
        var (original, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(20), cancellationToken: Ct);
        await using var store = NewStore();
        var hash = await store.WriteReleasePackageAsync(original, Ct);

        var damaged = bytesToDrop < 0 ? [] : original[..(original.Length - bytesToDrop)];
        await File.WriteAllBytesAsync(RdefPath(hash), damaged, Ct);

        var read = () => store.ReadReleasePackageAsync(hash);
        await read.Should().ThrowAsync<ReleasePackageIntegrityException>();
    }

    [Fact]
    public async Task A_definition_written_by_an_older_server_in_an_older_format_still_reads()
    {
        // The fixture is a real definition an earlier server stored (format v2), byte for byte,
        // under its content address. Nothing about it was rewritten for this check.
        var fixture = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "TestData", "StoredByOlderServer"), "*.rdef").Single();
        var hash = Path.GetFileNameWithoutExtension(fixture);
        Directory.CreateDirectory(Path.GetDirectoryName(RdefPath(hash))!);
        File.Copy(fixture, RdefPath(hash));

        await using var store = NewStore();
        var bytes = await store.ReadReleasePackageAsync(hash);

        var (package, metrics) = await ReleasePackageSerializer.DeserializeAsync(bytes, Ct);
        metrics.FormatVersion.Should().BeLessThan(ReleasePackageSerializer.Version);
        package.OutputArtifacts.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_definition_named_by_its_pre_BLAKE3_SHA256_address_still_reads()
    {
        // Stores from before July 2025 named definitions by SHA-256. They are accepted when that
        // hash matches, and refused like any other file when it does not.
        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(3), cancellationToken: Ct);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Directory.CreateDirectory(Path.GetDirectoryName(RdefPath(sha))!);
        await File.WriteAllBytesAsync(RdefPath(sha), bytes, Ct);

        await using var store = NewStore();
        (await store.ReadReleasePackageAsync(sha)).Should().Equal(bytes);

        bytes[10] ^= 1;
        await File.WriteAllBytesAsync(RdefPath(sha), bytes, Ct);
        var read = () => store.ReadReleasePackageAsync(sha);
        await read.Should().ThrowAsync<ReleasePackageIntegrityException>();
    }

    [Fact]
    public async Task Writing_a_definition_leaves_exactly_the_final_file_under_its_content_address()
    {
        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(5), cancellationToken: Ct);

        await using var store = NewStore();
        var hash = await store.WriteReleasePackageAsync(bytes, Ct);

        hash.Should().Be(Blake3Hex(bytes));
        (await File.ReadAllBytesAsync(RdefPath(hash), Ct)).Should().Equal(bytes);
        Directory.GetFiles(Path.Combine(_root, "Releases"), "*", SearchOption.AllDirectories)
            .Should().ContainSingle().Which.Should().Be(RdefPath(hash));
    }

    [Fact]
    public async Task Writing_a_definition_again_repairs_a_corrupt_copy()
    {
        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(5), cancellationToken: Ct);
        await using var store = NewStore();
        var hash = await store.WriteReleasePackageAsync(bytes, Ct);

        var rotten = (byte[])bytes.Clone();
        rotten[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(RdefPath(hash), rotten, Ct);

        await store.WriteReleasePackageAsync(bytes, Ct);

        (await store.ReadReleasePackageAsync(hash)).Should().Equal(bytes);
    }

    [Fact]
    public async Task Opening_a_store_removes_temp_files_an_interrupted_write_left_behind()
    {
        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(ManyArtifacts(5), cancellationToken: Ct);
        string hash;
        await using (var store = NewStore())
            hash = await store.WriteReleasePackageAsync(bytes, Ct);

        // What a crash between "temp written" and "renamed" leaves: a half-written temp file
        // next to the real definitions. It must never be mistaken for one.
        var orphan = RdefPath(hash) + "." + Guid.NewGuid().ToString("N") + DurableFile.TempSuffix;
        await File.WriteAllBytesAsync(orphan, bytes[..10], Ct);

        await using (var store = NewStore())
        {
            store.OrphanTempFilesRemoved.Should().Be(1);
            File.Exists(orphan).Should().BeFalse();
            (await store.ReadReleasePackageAsync(hash)).Should().Equal(bytes);
        }
    }
}
