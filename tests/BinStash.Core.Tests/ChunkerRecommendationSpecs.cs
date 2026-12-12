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

using BinStash.Core.Chunking;
using BinStash.Core.Tests.Helpers;
using FluentAssertions;

namespace BinStash.Core.Tests;

public sealed class ChunkerRecommendationSpecs : IDisposable
{
    // The average sizes the recommender tries, smallest to largest.
    private static readonly int[] CandidateAverages = [8 * 1024, 16 * 1024, 32 * 1024, 64 * 1024, 128 * 1024, 256 * 1024];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "binstash-recommend-" + Guid.NewGuid().ToString("N"));

    public ChunkerRecommendationSpecs() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private void WriteFolderWithDuplicatedContent()
    {
        var shared = ChunkerTestHelpers.RandomBytes(3 * 1024 * 1024, seed: 314);
        File.WriteAllBytes(Path.Combine(_folder, "build-1.bin"), shared);
        Directory.CreateDirectory(Path.Combine(_folder, "nested"));
        File.WriteAllBytes(Path.Combine(_folder, "nested", "build-2.bin"), shared);
        File.WriteAllBytes(Path.Combine(_folder, "other.bin"), ChunkerTestHelpers.RandomBytes(1024 * 1024, seed: 2718));
    }

    [Fact]
    public async Task Recommends_valid_settings_without_a_configured_chunker()
    {
        WriteFolderWithDuplicatedContent();
        var log = new List<string>();

        var result = await FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Dedupe, log.Add, TestContext.Current.CancellationToken);

        result.RecommendedMin.Should().BeGreaterThan(0);
        result.RecommendedAvg.Should().BeGreaterThan(result.RecommendedMin);
        result.RecommendedMax.Should().BeGreaterThan(result.RecommendedAvg);
        var useRecommendation = () => new FastCdcChunker(result.RecommendedMin, result.RecommendedAvg, result.RecommendedMax);
        useRecommendation.Should().NotThrow();

        // Two of the three files are identical, so every configuration dedupes.
        result.TotalChunks.Should().BeGreaterThan(result.UniqueChunks);
        result.DedupeRatio.Should().BeGreaterThan(1.0);
        log.Should().Contain(l => l.Contains("Found 3 files"));
    }

    [Fact]
    public async Task Instance_method_delegates_to_the_static_entry_point()
    {
        WriteFolderWithDuplicatedContent();
        var ct = TestContext.Current.CancellationToken;

        var viaStatic = await FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Throughput, cancellationToken: ct);
        IChunker chunker = new FastCdcChunker(4 * 1024, 8 * 1024, 64 * 1024);
        var viaInstance = await chunker.RecommendChunkerSettingsForTargetAsync(_folder, ChunkAnalysisTarget.Throughput, cancellationToken: ct);

        viaInstance.Should().BeEquivalentTo(viaStatic);
    }

    [Fact]
    public async Task Throughput_prefers_the_configuration_with_the_fewest_chunks()
    {
        WriteFolderWithDuplicatedContent();

        var result = await FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Throughput, cancellationToken: TestContext.Current.CancellationToken);

        result.RecommendedAvg.Should().Be(CandidateAverages[^1]);
    }

    [Fact]
    public async Task Balanced_picks_the_configuration_with_the_smallest_penalty()
    {
        WriteFolderWithDuplicatedContent();
        var ct = TestContext.Current.CancellationToken;

        var result = await FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Balanced, cancellationToken: ct);

        // Penalty = spread of chunk sizes + drift of the observed average from the configured one.
        var penalties = CandidateAverages.ToDictionary(avg => avg, avg => BalancedPenalty(avg, ct));
        var chosen = penalties[result.RecommendedAvg];
        chosen.Should().Be(penalties.Values.Min(),
            "balanced mode must minimise the penalty; penalties were {0}",
            string.Join(", ", penalties.Select(p => $"{p.Key}={p.Value}")));
    }

    [Fact]
    public async Task Empty_folder_is_rejected()
    {
        var act = () => FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Dedupe, cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("No files found*");
    }

    [Fact]
    public async Task Folder_of_only_empty_files_is_rejected()
    {
        await File.WriteAllBytesAsync(Path.Combine(_folder, "empty.bin"), [], TestContext.Current.CancellationToken);

        var act = () => FastCdcChunker.RecommendSettingsAsync(_folder, ChunkAnalysisTarget.Dedupe, cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*empty*");
    }

    [Fact]
    public async Task Missing_folder_is_rejected()
    {
        var missing = Path.Combine(_folder, "does-not-exist");

        var act = () => FastCdcChunker.RecommendSettingsAsync(missing, ChunkAnalysisTarget.Dedupe, cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<DirectoryNotFoundException>();
    }

    private int BalancedPenalty(int avg, CancellationToken ct)
    {
        var chunker = new FastCdcChunker(RoundUpToPowerOfTwo((int)(avg * 0.15)), avg, RoundUpToPowerOfTwo((int)(avg * 6.0)));
        var sizes = Directory.GetFiles(_folder, "*", SearchOption.AllDirectories)
            .SelectMany(f => chunker.GenerateChunkMap(f, ct))
            .Select(c => c.Length)
            .ToList();

        var observedAvg = (int)sizes.Average();
        var stdDev = Math.Sqrt(sizes.Average(x => Math.Pow(x - observedAvg, 2)));
        return (int)(stdDev + Math.Abs(avg - observedAvg));
    }

    private static int RoundUpToPowerOfTwo(int value)
    {
        var power = 1;
        while (power < value)
            power <<= 1;
        return power;
    }
}
