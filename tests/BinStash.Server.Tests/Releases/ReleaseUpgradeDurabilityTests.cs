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

using System.Text.Json;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage.Stats;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Stats;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.ReleaseUpgrade;
using FluentAssertions;
using HotChocolate.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BinStash.Server.Tests.Releases;

/// <summary>
/// The release-upgrade job rewrites a definition, repoints the row, then deletes the original
/// (audit finding F02). Its one unforgivable outcome is deleting the original while the
/// rewrite is not verifiably in place, so these run it against a real store and break the
/// rewrite on purpose.
/// </summary>
public sealed class ReleaseUpgradeDurabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-upgrade-tests", Guid.NewGuid().ToString("N"));
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ObjectStore _objectStore;
    private readonly ObjectStoreChunkStoreService _chunkStores;
    private readonly ServiceProvider _services;

    public ReleaseUpgradeDurabilityTests()
    {
        _objectStore = new ObjectStore(_root, maxOpenHandlers: 8, maxPackSize: 1024 * 1024);
        _chunkStores = new ObjectStoreChunkStoreService(_objectStore);

        var services = new ServiceCollection();
        services.AddDbContext<BinStashDbContext>(o => o.UseInMemoryDatabase(_dbName));
        services.AddSingleton<IChunkStoreService>(_chunkStores);
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _objectStore.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ReleasePackage Package(string releaseId) => new()
    {
        Version = "1.0.0",
        ReleaseId = releaseId,
        RepoId = "repo",
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        OutputArtifacts =
        [
            new OutputArtifact
            {
                Path = "bin/app.dll",
                ComponentName = "bin",
                Kind = OutputArtifactKind.File,
                RequiresBytePerfectReconstruction = true,
                Backing = new OpaqueBlobBacking { ContentHash = new Hash32(Blake3.Hasher.Hash("app"u8).AsSpan()), Length = 3 }
            }
        ]
    };

    /// <summary>
    /// Seeds one variant whose stored definition is in an "old" encoding (uncompressed), so the
    /// upgrade produces different bytes and therefore a new file and a delete of the old one.
    /// </summary>
    private async Task<(Guid JobId, Guid VariantId, string OldHash)> SeedAsync(int extraVariantsSharingTheDefinition = 0)
    {
        var (oldBytes, _) = await ReleasePackageSerializer.SerializeAsync(Package("rel-1"),
            new ReleasePackageSerializerOptions { EnableCompression = false }, Ct);
        var oldHash = await _objectStore.WriteReleasePackageAsync(oldBytes, Ct);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();

        var store = new ChunkStore("store", ChunkStoreType.Local, new LocalFolderBackendSettings { Path = _root });
        var repo = new Repository { Name = "repo", ChunkStore = store, TenantId = Guid.NewGuid() };
        var release = new Release { Id = Guid.NewGuid(), Version = "1.0.0", Repository = repo, CreatedAt = DateTimeOffset.UtcNow };

        ReleaseVariant NewVariant(string target) => new()
        {
            ReleaseId = release.Id,
            Release = release,
            TargetKey = target,
            ReleaseDefinitionChecksum = Hash32.FromHexString(oldHash),
            CreatedAt = DateTimeOffset.UtcNow,
            SerializerVersion = 4,
        };

        var variant = NewVariant(ReleaseTarget.Default);
        db.ChunkStores.Add(store);
        db.Repositories.Add(repo);
        db.Releases.Add(release);
        db.ReleaseVariants.Add(variant);

        // A second variant naming the same definition file, but already on the current format,
        // so the job leaves its row alone.
        for (var i = 0; i < extraVariantsSharingTheDefinition; i++)
        {
            var shared = NewVariant($"linux-x{i}");
            shared.SerializerVersion = ReleasePackageSerializer.Version;
            db.ReleaseVariants.Add(shared);
        }

        var job = new BackgroundJob
        {
            Id = Guid.NewGuid(),
            JobType = "ReleaseUpgrade",
            JobData = JsonSerializer.Serialize(new ReleaseUpgradeJobData
            {
                ChunkStoreId = store.Id,
                TargetSerializerVersion = ReleasePackageSerializer.Version
            })
        };
        db.BackgroundJobs.Add(job);

        await db.SaveChangesAsync(Ct);
        return (job.Id, variant.Id, oldHash);
    }

    private ReleaseUpgradeService NewService()
        => new(_services, new NullTopicEventSender(), NullLogger<ReleaseUpgradeService>.Instance);

    private async Task<(ReleaseVariant Variant, BackgroundJob Job)> ReloadAsync(Guid variantId, Guid jobId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
        return (await db.ReleaseVariants.AsNoTracking().SingleAsync(v => v.Id == variantId, Ct),
                await db.BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct));
    }

    [Fact]
    public async Task A_verified_rewrite_repoints_the_row_and_only_then_removes_the_old_definition()
    {
        var (jobId, variantId, oldHash) = await SeedAsync();

        await NewService().ExecuteAsync(jobId, Ct);

        var (variant, job) = await ReloadAsync(variantId, jobId);
        job.Status.Should().Be(BackgroundJobStatus.Completed);
        var newHash = variant.ReleaseDefinitionChecksum.ToHexString();
        newHash.Should().NotBe(oldHash);
        variant.SerializerVersion.Should().Be(ReleasePackageSerializer.Version);

        (await _objectStore.ReadReleasePackageAsync(newHash)).Should().NotBeEmpty();
        _chunkStores.Deleted.Should().Equal(oldHash);
    }

    [Fact]
    public async Task A_rewrite_that_does_not_read_back_intact_never_touches_the_row_or_the_old_definition()
    {
        var (jobId, variantId, oldHash) = await SeedAsync();

        // The new file lands, then rots before it can be verified: what verification exists for.
        _chunkStores.CorruptNextStoredPackage = true;

        await NewService().ExecuteAsync(jobId, Ct);

        var (variant, job) = await ReloadAsync(variantId, jobId);
        job.Status.Should().Be(BackgroundJobStatus.Failed);
        variant.ReleaseDefinitionChecksum.ToHexString().Should().Be(oldHash, "the row must keep naming the file that is known good");
        variant.SerializerVersion.Should().Be(4);

        _chunkStores.Deleted.Should().BeEmpty();
        var oldBytes = await _objectStore.ReadReleasePackageAsync(oldHash);
        (await ReleasePackageSerializer.DeserializeAsync(oldBytes, Ct)).Package.ReleaseId.Should().Be("rel-1");
    }

    [Fact]
    public async Task An_old_definition_still_named_by_another_variant_is_kept()
    {
        var (jobId, variantId, oldHash) = await SeedAsync(extraVariantsSharingTheDefinition: 1);

        await NewService().ExecuteAsync(jobId, Ct);

        var (variant, _) = await ReloadAsync(variantId, jobId);
        variant.ReleaseDefinitionChecksum.ToHexString().Should().NotBe(oldHash);
        _chunkStores.Deleted.Should().BeEmpty("another variant still points at the old file");
        (await _objectStore.ReadReleasePackageAsync(oldHash)).Should().NotBeEmpty();
    }

    // -------------------------------------------------------------------------
    // Fakes

    private sealed class NullTopicEventSender : ITopicEventSender
    {
        public ValueTask SendAsync<TMessage>(string topicName, TMessage message, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }

    /// <summary>Release-definition calls go to a real <see cref="ObjectStore"/>; nothing else is used by the job.</summary>
    private sealed class ObjectStoreChunkStoreService(ObjectStore store) : IChunkStoreService
    {
        public List<string> Deleted { get; } = [];

        /// <summary>Flips a bit in the next definition right after it is durably written.</summary>
        public bool CorruptNextStoredPackage { get; set; }

        public async Task<bool> StoreReleasePackageAsync(ChunkStore chunkStore, ReadOnlyMemory<byte> packageData)
        {
            var hash = await store.WriteReleasePackageAsync(packageData);
            if (CorruptNextStoredPackage)
            {
                CorruptNextStoredPackage = false;
                var path = Path.Combine(store.BasePath, "Releases", hash[..3], hash + ".rdef");
                var bytes = await File.ReadAllBytesAsync(path);
                bytes[bytes.Length / 2] ^= 0x04;
                await File.WriteAllBytesAsync(path, bytes);
            }

            return true;
        }

        public async Task<byte[]?> RetrieveReleasePackageAsync(ChunkStore chunkStore, string packageId)
            => await store.ReadReleasePackageAsync(packageId);

        public async Task<bool> DeleteReleasePackageAsync(ChunkStore chunkStore, string packageId)
        {
            Deleted.Add(packageId);
            return await store.DeleteReleasePackageAsync(packageId);
        }

        public Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(ChunkStore s, string chunkId, ReadOnlyMemory<byte> chunkData) => throw new NotSupportedException();
        public Task<byte[]?> RetrieveChunkAsync(ChunkStore s, string chunkId) => throw new NotSupportedException();
        public Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ChunkStore s, ReadOnlyMemory<byte> recordBlob) => throw new NotSupportedException();
        public Task<byte[]?> RetrieveFileDefinitionAsync(ChunkStore s, string fileHashHex) => Task.FromResult<byte[]?>(null);
        public Task<bool> RebuildStorageAsync(ChunkStore s) => throw new NotSupportedException();
        public Task<bool> RebuildStorageWithProgressAsync(ChunkStore s, IProgress<bool> progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(ChunkStore s, IReadOnlyCollection<string> fileHashes) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(ChunkStore s, IReadOnlyCollection<string> packageIds) => throw new NotSupportedException();
        public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync(ChunkStore s) => throw new NotSupportedException();
    }
}
