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

using System.IO.Compression;
using System.Security.Cryptography;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Chunking;
using BinStash.Core.Ingestion.Abstractions;
using BinStash.Core.Ingestion.Execution;
using BinStash.Core.Ingestion.Formats.Plain;
using BinStash.Core.Ingestion.Formats.Zip;
using BinStash.Core.Ingestion.Models;
using BinStash.Core.Serialization;
using FluentAssertions;

namespace BinStash.Core.Tests;

/// <summary>
/// F26: a release that contains a ZIP must give that ZIP back byte for byte, including members
/// the old semantic path dropped (over 16 MiB, empty, directory entries). Runs the CLI's
/// ingestion pipeline (discovery, format handlers, validation, hashing, chunking) and rebuilds
/// every file from its chunk map, then checks the release definition's paths and components.
/// </summary>
public sealed class ReleaseIngestRoundTripSpecs : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-roundtrip-" + Guid.NewGuid().ToString("N"));

    public ReleaseIngestRoundTripSpecs()
    {
        Directory.CreateDirectory(Path.Combine(_root, "app", "sub"));
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "root readme");
        File.WriteAllBytes(Path.Combine(_root, "LICENSE"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_root, "empty.dat"), []);
        File.WriteAllText(Path.Combine(_root, "app", "app.exe"), "exe");
        File.WriteAllText(Path.Combine(_root, "app", "sub", "config.json"), "{}");
        WriteZipWithDroppedMemberKinds(Path.Combine(_root, "app", "bundle.zip"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // Mirrors the registrations in BinStash.Cli/Program.cs.
    private static ReleaseIngestionEngine CreateEngine(ZipIngestionOptions zipOptions) => new(
        new DefaultInputFormatDetector(),
        new DefaultIngestionPlanner(),
        new IInputFormatHandler[]
        {
            new PlainFileFormatHandler(),
            new ZipFormatHandler(
                new ZipArchiveInspector(),
                new ZipEntryStreamFactory(),
                new ZipReconstructionPlanner(new ZipMemberSelectionPolicy(), zipOptions),
                new ZipRecipeBuilder())
        });

    private static void WriteZipWithDroppedMemberKinds(string path)
    {
        var big = new byte[17 * 1024 * 1024];
        new Random(26).NextBytes(big);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        zip.CreateEntry("docs/");
        zip.CreateEntry("empty.txt");
        using (var s = zip.CreateEntry("big.bin", CompressionLevel.NoCompression).Open())
            s.Write(big);
        using (var s = zip.CreateEntry("small.txt").Open())
            s.Write("small"u8);
    }

    [Fact]
    public async Task Every_file_including_a_zip_with_large_empty_and_directory_members_round_trips_byte_identical()
    {
        var componentMap = new Dictionary<string, Component>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = new() { Name = "app", Files = new() }
        };

        var inputs = new InputDiscoveryService().DiscoverFiles(_root, componentMap, includeRootFiles: true);
        var result = await CreateEngine(new ZipIngestionOptions()).IngestAsync(inputs, componentMap, TestContext.Current.CancellationToken);

        IngestionResultValidator.EnsureEveryInputIsStoredByteExact(inputs, result);

        var processor = new ContentProcessor();
        var hashing = processor.HashStorageWorkItems(result);
        var bind = new IngestionExecutionContext(result);
        foreach (var item in hashing.ItemResults)
            bind.BindStoredContent(hashing.WorkItems.First(x => x.Identity == item.WorkItemIdentity), item.Hash, item.Length);

        IngestionResultValidator.EnsureContentBound(inputs, result);

        var chunker = new FastCdcChunker(64 * 1024, 256 * 1024, 1024 * 1024);
        var chunkMaps = processor.GenerateChunkMaps(hashing, result, chunker, hashing.ContentHashes.Keys.ToHashSet()).FileChunkMaps;

        result.OutputArtifacts.Should().HaveCount(6);
        result.OutputArtifacts.Should().OnlyContain(x => x.Backing is OpaqueBlobBacking && x.RequiresBytePerfectReconstruction);

        foreach (var artifact in result.OutputArtifacts)
        {
            var source = Path.Combine(_root, artifact.Path);
            var expected = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
            var contentHash = ((OpaqueBlobBacking)artifact.Backing).ContentHash!.Value;

            // Rebuilt the way a download does: from the stored chunks, in chunk-map order. An
            // empty file stores no chunks, so it has no chunk map at all.
            var rebuilt = chunkMaps.TryGetValue(contentHash, out var map)
                ? Reassemble(map)
                : [];

            SHA256.HashData(rebuilt).Should().Equal(SHA256.HashData(expected), $"'{artifact.Path}' must round-trip byte for byte");
        }

        // The ZIP still lists every member it went in with.
        using (var zip = ZipFile.OpenRead(Path.Combine(_root, "app", "bundle.zip")))
            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo("docs/", "empty.txt", "big.bin", "small.txt");
    }

    [Fact]
    public async Task Root_files_read_back_from_the_release_definition_as_the_default_component_without_a_prefix()
    {
        var componentMap = new Dictionary<string, Component>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = new() { Name = "app", Files = new() }
        };

        var inputs = new InputDiscoveryService().DiscoverFiles(_root, componentMap, includeRootFiles: true);
        var result = await CreateEngine(new ZipIngestionOptions()).IngestAsync(inputs, componentMap, TestContext.Current.CancellationToken);

        var package = new ReleasePackage
        {
            Version = "1.0",
            ReleaseId = "r",
            RepoId = "repo",
            CreatedAt = DateTimeOffset.UtcNow,
            OutputArtifacts = result.OutputArtifacts
                .Select((x, i) => new OutputArtifact
                {
                    Path = x.Path,
                    ComponentName = x.ComponentName,
                    Kind = x.Kind,
                    RequiresBytePerfectReconstruction = x.RequiresBytePerfectReconstruction,
                    Backing = new OpaqueBlobBacking { ContentHash = HashOf(i), Length = i }
                })
                .ToList()
        };

        var (bytes, _) = await ReleasePackageSerializer.SerializeAsync(package, cancellationToken: TestContext.Current.CancellationToken);
        var read = (await ReleasePackageSerializer.DeserializeAsync(bytes, TestContext.Current.CancellationToken)).Package;

        read.OutputArtifacts.Select(x => (x.Path, x.ComponentName)).Should().BeEquivalentTo(new[]
        {
            ("readme.txt", "default"),
            ("LICENSE", "default"),
            ("empty.dat", "default"),
            ("app/app.exe", "app"),
            ("app/sub/config.json", "app"),
            ("app/bundle.zip", "app")
        });
    }

    [Fact]
    public async Task Ingestion_refuses_to_upload_when_semantic_zip_extraction_is_enabled()
    {
        // The semantic path stays in the code but is opt-in; if anything ever turns it on, the
        // upload must stop instead of publishing a ZIP that cannot be given back.
        var componentMap = new Dictionary<string, Component>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = new() { Name = "app", Files = new() }
        };

        var inputs = new InputDiscoveryService().DiscoverFiles(_root, componentMap);
        var result = await CreateEngine(new ZipIngestionOptions { EnableSemanticExtraction = true }).IngestAsync(inputs, componentMap, TestContext.Current.CancellationToken);

        var act = () => IngestionResultValidator.EnsureEveryInputIsStoredByteExact(inputs, result);

        act.Should().Throw<IngestionIntegrityException>().WithMessage("*byte for byte*app/bundle.zip*");
    }

    [Fact]
    public void Validation_fails_when_an_input_was_not_planned()
    {
        var component = new Component { Name = "app" };
        var inputs = new[]
        {
            new InputItem(Path.Combine(_root, "app", "app.exe"), "app/app.exe", "app.exe", component, 3, DateTimeOffset.UtcNow)
        };

        var act = () => IngestionResultValidator.EnsureEveryInputIsStoredByteExact(inputs, new IngestionResult());

        act.Should().Throw<IngestionIntegrityException>().WithMessage("*not planned*app/app.exe*");
    }

    [Fact]
    public async Task Validation_fails_when_a_file_changed_length_after_discovery()
    {
        var componentMap = new Dictionary<string, Component>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = new() { Name = "app", Files = new() }
        };

        var inputs = new InputDiscoveryService().DiscoverFiles(_root, componentMap);
        var result = await CreateEngine(new ZipIngestionOptions()).IngestAsync(inputs, componentMap, TestContext.Current.CancellationToken);

        await File.AppendAllTextAsync(Path.Combine(_root, "app", "app.exe"), "grown", TestContext.Current.CancellationToken);

        var hashing = new ContentProcessor().HashStorageWorkItems(result);
        var bind = new IngestionExecutionContext(result);
        foreach (var item in hashing.ItemResults)
            bind.BindStoredContent(hashing.WorkItems.First(x => x.Identity == item.WorkItemIdentity), item.Hash, item.Length);

        var act = () => IngestionResultValidator.EnsureContentBound(inputs, result);

        act.Should().Throw<IngestionIntegrityException>().WithMessage("*changed*app/app.exe*");
    }

    private static byte[] Reassemble(IEnumerable<ChunkMapEntry> map)
    {
        using var output = new MemoryStream();
        foreach (var entry in map)
        {
            using var source = File.OpenRead(entry.FilePath);
            source.Seek(entry.Offset, SeekOrigin.Begin);
            var buffer = new byte[entry.Length];
            source.ReadExactly(buffer);
            output.Write(buffer);
        }

        return output.ToArray();
    }

    private static Hash32 HashOf(int i)
    {
        var bytes = new byte[32];
        bytes[0] = (byte)(i + 1);
        return new Hash32(bytes);
    }
}
