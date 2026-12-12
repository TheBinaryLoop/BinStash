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

namespace BinStash.Infrastructure.Storage.Gc;

/// <summary>
/// The index entries of one bucket that a garbage-collection reclaim has condemned.
/// </summary>
/// <remarks>
/// <para>
/// Lives at the store, not in the bucket handler, so it survives the handler being evicted from
/// the LRU cache and re-created while a reclaim is in progress. An entry is identified by its
/// location, not only its hash: once a write has stored a fresh copy of the object and repointed
/// the index, the hash is no longer condemned even though the old location still is.
/// </para>
/// <para>
/// Every "is it already stored?" decision consults this (dedup on write, the index-only check);
/// reads do not, because the bytes stay valid until the compaction publishes.
/// </para>
/// </remarks>
internal sealed class GcDoomedEntries
{
    private readonly ConcurrentDictionary<Hash32, (int FileNo, long Offset)> _entries = new();

    public bool IsEmpty => _entries.IsEmpty;

    public void Add(Hash32 hash, int fileNo, long offset) => _entries[hash] = (fileNo, offset);

    /// <summary>Removes the condemnation of <paramref name="hash"/> if it is still the one at this location.</summary>
    public void Remove(Hash32 hash, int fileNo, long offset)
        => _entries.TryRemove(new KeyValuePair<Hash32, (int, long)>(hash, (fileNo, offset)));

    /// <summary>True when the index entry of <paramref name="hash"/> at this location is condemned.</summary>
    public bool IsDoomed(Hash32 hash, int fileNo, long offset)
        => !_entries.IsEmpty && _entries.TryGetValue(hash, out var at) && at.FileNo == fileNo && at.Offset == offset;
}
