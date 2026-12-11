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

namespace BinStash.Infrastructure.Storage;

/// <summary>
/// Provides cached access to object stores rooted at base paths: one <see cref="ObjectStore"/>
/// — and so one store lock — per store root per process.
/// </summary>
public static class ObjectStoreManager
{
    private static readonly ConcurrentDictionary<string, ObjectStore> ObjectStores = new(PathComparer);
    private static readonly Lock CreateLock = new();

    /// <summary>Windows paths are case-insensitive; elsewhere two spellings are two directories.</summary>
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Returns the process-wide store for <paramref name="basePath"/>, opening (and locking) it
    /// on first use.
    /// </summary>
    /// <exception cref="Durability.StoreLockedException">Another process holds the store.</exception>
    public static ObjectStore GetOrCreateChunkStorage(string basePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);
        var key = NormalizeKey(basePath);

        if (ObjectStores.TryGetValue(key, out var existing))
            return existing;

        // Not GetOrAdd: its factory may run twice under a race, and a second ObjectStore on the
        // same root fails on the store lock the first one already holds.
        lock (CreateLock)
        {
            if (ObjectStores.TryGetValue(key, out existing))
                return existing;

            var store = new ObjectStore(basePath);
            ObjectStores[key] = store;
            return store;
        }
    }

    /// <summary>Drops a store that is being disposed, so the next caller opens a fresh, locked one.</summary>
    internal static void Forget(ObjectStore store)
    {
        ObjectStores.TryRemove(new KeyValuePair<string, ObjectStore>(NormalizeKey(store.BasePath), store));
    }

    /// <summary>
    /// One key per directory regardless of how it was spelled ("x", "x/", "./x"), so differently
    /// written settings do not open the same root twice.
    /// </summary>
    private static string NormalizeKey(string basePath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
}