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

using System.Diagnostics;
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Server.Helpers;
using Microsoft.EntityFrameworkCore;
using Path = System.IO.Path;

namespace BinStash.Server.HostedServices;

public sealed class ChunkStoreProbeService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ChunkStoreProbeCache _cache;
    private readonly ILogger<ChunkStoreProbeService> _logger;
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(15);
    private readonly int _maxConcurrency = 4;

    public ChunkStoreProbeService(IServiceProvider services, ChunkStoreProbeCache cache, ILogger<ChunkStoreProbeService> logger)
    {
        _services = services;
        _cache = cache;
        _logger = logger;
    }
    
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var semaphore = new SemaphoreSlim(_maxConcurrency);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                IReadOnlyList<ChunkStore> stores;

                try
                {
                    using var scope = _services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
                    stores = await db.ChunkStores.AsNoTracking().ToListAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to query chunk stores");

                    try
                    {
                        await Task.Delay(_interval, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                var tasks = stores.Select(async s =>
                {
                    await semaphore.WaitAsync(stoppingToken);
                    try
                    {
                        var probe = await ProbeChunkStoreAsync(s, stoppingToken);
                        return WithIntegrityStatus(s, probe);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToArray();

                ChunkStoreProbeResult[] results;
                try
                {
                    results = await Task.WhenAll(tasks);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                _cache.Update(results);

                try
                {
                    await Task.Delay(_interval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// Downgrades a healthy probe to Degraded when the store has buckets whose index is known to
    /// be incomplete. The probe file round-trip says nothing about the index, and a degraded
    /// bucket is exactly the state in which garbage collection used to destroy live data, so it
    /// has to be visible on the health endpoint rather than only in the log.
    /// </summary>
    private ChunkStoreProbeResult WithIntegrityStatus(ChunkStore store, ChunkStoreProbeResult probe)
    {
        // Only an existing local store is asked: opening storage for a missing root would create it
        // and hide the "RootPath does not exist" verdict.
        if (probe.Status == "Unhealthy" || store.BackendSettings is not LocalFolderBackendSettings local || !Directory.Exists(local.Path))
            return probe;

        try
        {
            var degraded = _services.GetRequiredService<IChunkStoreStorageFactory>().Create(store).DegradedBuckets;
            if (degraded.Count == 0)
                return probe;

            var detail = string.Join("; ", degraded.Take(5).Select(static kv => $"{kv.Key}: {kv.Value}"));
            var message = $"{degraded.Count} bucket(s) degraded (index incomplete; GC purge and compaction refused until a rebuild succeeds): {detail}";
            return probe with { Status = "Degraded", Error = probe.Error is null ? message : $"{probe.Error}; {message}" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not read the integrity state of chunk store {StoreId}", store.Id);
            return probe;
        }
    }

    private static async Task<ChunkStoreProbeResult> ProbeChunkStoreAsync(ChunkStore store, CancellationToken cancellationToken)
    {
        var ts = DateTimeOffset.UtcNow;

        // Only local-folder stores can be probed via filesystem; other types should implement their own probe logic
        if (store.BackendSettings is not LocalFolderBackendSettings localSettings)
        {
            return new(store.Id, store.Name, $"[{store.Type}]", "Healthy", "Non-local store probing not yet implemented", 0, null, 0, 0, ts);
        }

        var root = localSettings.Path;

        try
        {
            if (!Directory.Exists(root))
                return new(store.Id, store.Name, root, "Unhealthy", "RootPath does not exist", 0, null, 0, 0, ts);

            var drive = new DriveInfo(Path.GetPathRoot(root)!);
            var free = drive.AvailableFreeSpace;
            var total = drive.TotalSize;

            if (store.MinFreeBytes is { } min && free < min)
                return new(store.Id, store.Name, root, "Degraded", $"Low disk space: {free} < {min}", free, total, 0, 0, ts);

            if (store.ProbeMode == ProbeMode.ReadOnly)
                return new(store.Id, store.Name, root, "Healthy", null, free, total, 0, 0, ts);

            var healthDir = Path.Combine(root, ".health");
            Directory.CreateDirectory(healthDir);

            var file = Path.Combine(healthDir, $"probe-{store.Id}-{Guid.NewGuid():N}.bin");
            var data = new byte[16 * 1024];
            Random.Shared.NextBytes(data);

            var sw = Stopwatch.StartNew();
            await using (var fs = new FileStream(
                             file,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await fs.WriteAsync(data, cancellationToken);
                await fs.FlushAsync(cancellationToken);
            }
            sw.Stop();
            var writeMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            var readBack = await File.ReadAllBytesAsync(file, cancellationToken);
            sw.Stop();
            var readMs = sw.Elapsed.TotalMilliseconds;

            File.Delete(file);

            if (!readBack.AsSpan().SequenceEqual(data))
                return new(store.Id, store.Name, root, "Unhealthy", "Readback mismatch", free, total, writeMs, readMs, ts);

            return new(store.Id, store.Name, root, "Healthy", null, free, total, writeMs, readMs, ts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new(store.Id, store.Name, root, "Unhealthy", ex.Message, 0, null, 0, 0, ts);
        }
        catch (IOException ex)
        {
            return new(store.Id, store.Name, root, "Unhealthy", ex.Message, 0, null, 0, 0, ts);
        }
        catch (Exception ex)
        {
            return new(store.Id, store.Name, root, "Unhealthy", ex.ToString(), 0, null, 0, 0, ts);
        }
    }
}
