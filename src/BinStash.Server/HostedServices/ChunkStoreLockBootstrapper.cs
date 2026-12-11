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

using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.Durability;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.HostedServices;

/// <summary>
/// Opens — and so locks — every local chunk store at startup, before any hosted service or
/// request can touch one.
/// </summary>
/// <remarks>
/// <para>
/// Stores are otherwise opened lazily, on the first request or job that needs one. Locking only
/// then would let a second server instance start, report healthy and accept traffic, and fail
/// on its first write — or, worse, run a scheduled collection the moment the first instance
/// releases the lock. Taking every lock up front makes a second instance on the same storage
/// fail to start at all, with the path and holder in the error.
/// </para>
/// <para>
/// Only lock contention is fatal. A store whose root cannot be opened for another reason
/// (missing mount, permissions) is logged and skipped, which is the behaviour it had before:
/// it fails when used, and the health probe reports it.
/// </para>
/// </remarks>
public static class ChunkStoreLockBootstrapper
{
    /// <summary>
    /// Opens — and so locks — a chunk store that is about to be created, before its row is
    /// saved. Without this a store created at runtime would stay unlocked until first use, and a
    /// second instance started in the meantime would take it at startup instead of refusing.
    /// </summary>
    /// <returns>False with an operator-facing reason when another process already holds the path.</returns>
    public static bool TryOpenNewStore(IChunkStoreStorageFactory factory, ChunkStore store, out string? error)
    {
        error = null;
        if (store.Type != ChunkStoreType.Local)
            return true;

        try
        {
            factory.Create(store);
            return true;
        }
        catch (StoreLockedException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <exception cref="StoreLockedException">A store is held by another process.</exception>
    public static void AcquireAll(IServiceProvider services, ILogger logger)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IChunkStoreStorageFactory>();

        var stores = db.ChunkStores.AsNoTracking().Where(s => s.Type == ChunkStoreType.Local).ToList();

        foreach (var store in stores)
        {
            try
            {
                factory.Create(store);
                logger.LogInformation("Chunk store '{StoreName}' ({StoreId}) opened and locked", store.Name, store.Id);
            }
            catch (StoreLockedException ex)
            {
                logger.LogCritical("Refusing to start: {Reason}", ex.Message);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                logger.LogError(ex, "Chunk store '{StoreName}' ({StoreId}) could not be opened at startup; it will be retried on first use",
                    store.Name, store.Id);
            }
        }
    }
}
