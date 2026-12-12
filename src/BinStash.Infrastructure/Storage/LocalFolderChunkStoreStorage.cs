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

using System.Collections.Concurrent;
using BinStash.Contracts.Hashing;
using BinStash.Core.Storage;
using BinStash.Core.Storage.Gc;
using BinStash.Core.Storage.Stats;

namespace BinStash.Infrastructure.Storage;

public class LocalFolderChunkStoreStorage : IChunkStoreStorage, IDisposable, IAsyncDisposable
{
    private readonly ObjectStore _objectStore;
    
    public LocalFolderChunkStoreStorage(string basePath)
    {
        Directory.CreateDirectory(basePath);
        _objectStore = ObjectStoreManager.GetOrCreateChunkStorage(basePath);
    }

    /// <summary>
    /// Wraps a store the caller opened and owns, bypassing the process-wide
    /// <see cref="ObjectStoreManager"/> (which never releases a store). For tests.
    /// </summary>
    internal LocalFolderChunkStoreStorage(ObjectStore objectStore)
    {
        _objectStore = objectStore;
    }

    public Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync()
    {
        return _objectStore.GetPhysicalStatsAsync();
    }

    public Task<bool> RebuildStorageAsync()
    {
        return _objectStore.RebuildStorageAsync();
    }

    /// <inheritdoc/>
    public Task<bool> RebuildStorageWithProgressAsync(IProgress<bool> progress, CancellationToken cancellationToken)
    {
        return _objectStore.RebuildStorageWithProgressAsync(progress, cancellationToken);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> LastRebuildFailures => _objectStore.RebuildFailures;

    /// <inheritdoc/>
    public IReadOnlyList<string> LastRebuildSkippedEntries => _objectStore.RebuildSkippedEntries;

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> DegradedBuckets => _objectStore.Integrity.DegradedBuckets;

    /// <inheritdoc/>
    public Task VerifyAsync(IProgress<StoreVerifyBucketReport> progress, CancellationToken cancellationToken)
        => _objectStore.VerifyAsync(progress, cancellationToken);

    /// <inheritdoc/>
    public Task<bool> ContainsChunkAsync(string hashHex) => _objectStore.ContainsChunkAsync(hashHex);

    /// <inheritdoc />
    public string? WhyBucketUnavailable(string bucket) => _objectStore.WhyBucketUnavailable(bucket);

    /// <inheritdoc/>
    public Task<IReadOnlyList<Hash32>> FindChunksNotStoredAsync(IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken)
        => _objectStore.FindChunksNotStoredAsync(hashes, cancellationToken);

    public Task<IReadOnlyList<Hash32>> FindFileDefinitionsNotStoredAsync(IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken)
        => _objectStore.FindFileDefinitionsNotStoredAsync(hashes, cancellationToken);

    /// <inheritdoc/>
    public Task<bool> ReplaceFileDefinitionAsync(ReadOnlyMemory<byte> recordBlob, string reason)
        => _objectStore.ReplaceFileDefinitionAsync(recordBlob, reason);

    /// <inheritdoc/>
    public IChunkStoreGarbageCollector? GarbageCollector => _objectStore.GarbageCollector;
    
    public async Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(string key, ReadOnlyMemory<byte> data)
    {
        var (wasNew, bytesWritten) = await _objectStore.WriteChunkAsync(data);
        return (true, wasNew, bytesWritten);
    }

    public Task<byte[]?> RetrieveChunkAsync(string key)
    {
        return _objectStore.ReadChunkAsync(key)!;
    }

    public async Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ReadOnlyMemory<byte> recordBlob)
    {
        var (fileHash, wasNew, bytesWritten) = await _objectStore.WriteFileDefinitionAsync(recordBlob);
        return (true, fileHash, wasNew, bytesWritten);
    }

    public Task<byte[]?> RetrieveFileDefinitionAsync(string fileHashHex)
    {
        return _objectStore.ReadFileDefinitionBlobAsync(fileHashHex)!;
    }

    public async Task<bool> StoreReleasePackageAsync(ReadOnlyMemory<byte> packageData)
    {
        await _objectStore.WriteReleasePackageAsync(packageData);
        return true;
    }

    public async Task<byte[]?> RetrieveReleasePackageAsync(string key)
    {
        return await _objectStore.ReadReleasePackageAsync(key);
    }
    
    public async Task<bool> DeleteReleasePackageAsync(string packageId)
    {
        return await _objectStore.DeleteReleasePackageAsync(packageId);
    }

    public async Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(IReadOnlyCollection<string> fileHashHexes)
    {
        var result = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var throttler = new SemaphoreSlim(16);

        await Task.WhenAll(fileHashHexes.Select(async hex =>
        {
            await throttler.WaitAsync();
            try
            {
                var data = await RetrieveFileDefinitionAsync(hex);
                if (data != null)
                    result[hex] = data;
            }
            finally
            {
                throttler.Release();
            }
        }));

        return new Dictionary<string, byte[]>(result, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(IReadOnlyCollection<string> packageIds)
    {
        var result = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var throttler = new SemaphoreSlim(16);

        await Task.WhenAll(packageIds.Select(async hash =>
        {
            await throttler.WaitAsync();
            try
            {
                var data = await RetrieveReleasePackageAsync(hash);
                if (data != null)
                    result[hash] = data;
            }
            finally
            {
                throttler.Release();
            }
        }));

        return new Dictionary<string, byte[]>(result, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<string, object>> GetStorageStatsAsync()
    {
        return (await _objectStore.GetStatisticsAsync()).ToDictionary();
    }
    
    public void Dispose() => _objectStore.Dispose();
    public ValueTask DisposeAsync() => _objectStore.DisposeAsync();
}