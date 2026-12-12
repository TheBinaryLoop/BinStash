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

using BinStash.Contracts.Hashing;
using BinStash.Core.Storage.Gc;
using BinStash.Core.Storage.Stats;

namespace BinStash.Core.Storage;

public interface IChunkStoreStorage
{
    /// <summary>
    /// Stores a chunk, deduplicating on content.
    /// </summary>
    /// <returns>
    /// Success, whether the bytes were newly written, and the physical size of the stored entry.
    /// <c>BytesWritten</c> is reported for an already-present chunk too: the pack store and the
    /// database catalogue can drift apart (a crash between the two writes, or a garbage-collection
    /// quarantine that dropped the catalogue row on purpose), and a caller healing that drift needs
    /// a size to record. Use <c>WasNew</c>, not <c>BytesWritten</c>, for "did this add data?".
    /// </returns>
    Task<(bool Success, bool WasNew, int BytesWritten)> StoreChunkAsync(string key, ReadOnlyMemory<byte> data);
    Task<byte[]?> RetrieveChunkAsync(string key);

    /// <summary>
    /// Stores a serialised <c>FileDefinitionRecord</c> blob in the pack store.
    /// The index key is the <c>FileHash</c> embedded in the record (BLAKE3 of the original file bytes).
    /// </summary>
    /// <returns>
    /// Success flag, file hash (<c>BLAKE3(file bytes)</c>), whether the blob was newly written,
    /// and the physical size of the stored entry (reported for an existing entry as well — see
    /// <see cref="StoreChunkAsync"/>).
    /// </returns>
    Task<(bool Success, Hash32 FileHash, bool WasNew, int BytesWritten)> StoreFileDefinitionAsync(ReadOnlyMemory<byte> recordBlob);

    /// <summary>
    /// Retrieves the raw <c>FileDefinitionRecord</c> blob by its file hash
    /// (<c>BLAKE3(file bytes)</c>).
    /// </summary>
    Task<byte[]?> RetrieveFileDefinitionAsync(string fileHashHex);

    Task<bool> StoreReleasePackageAsync(ReadOnlyMemory<byte> packageData);
    Task<byte[]?> RetrieveReleasePackageAsync(string key);
    Task<bool> DeleteReleasePackageAsync(string packageId);

    /// <summary>
    /// Retrieves multiple file definition blobs in parallel, keyed by
    /// their file-hash hex strings.
    /// </summary>
    Task<Dictionary<string, byte[]>> RetrieveFileDefinitionsAsync(IReadOnlyCollection<string> fileHashHexes);
    Task<Dictionary<string, byte[]>> RetrieveReleasePackagesAsync(IReadOnlyCollection<string> packageIds);
    Task<ChunkStorePhysicalStats> GetPhysicalStatsAsync();

    Task<bool> RebuildStorageAsync();

    /// <summary>
    /// Rebuilds the storage index, reporting incremental progress via <paramref name="progress"/>.
    /// The progress callback receives <c>true</c> when a bucket succeeded, <c>false</c> when it failed.
    /// </summary>
    Task<bool> RebuildStorageWithProgressAsync(IProgress<bool> progress, CancellationToken cancellationToken);

    /// <summary>
    /// One entry per bucket that failed during the most recent rebuild, describing why.
    /// Empty when the last rebuild succeeded.
    /// </summary>
    IReadOnlyList<string> LastRebuildFailures { get; }

    /// <summary>
    /// Damaged pack ranges the most recent rebuild skipped while re-indexing every valid entry
    /// around them. Empty when no damage was found.
    /// </summary>
    IReadOnlyList<string> LastRebuildSkippedEntries => [];

    /// <summary>
    /// Buckets whose index is known to be incomplete (<c>category/prefix</c> → reason). Reads in
    /// such a bucket still serve what the loaded index resolves, but GC purge and compaction are
    /// refused for it until an index rebuild succeeds. Empty for a healthy store.
    /// </summary>
    IReadOnlyDictionary<string, string> DegradedBuckets => new Dictionary<string, string>();

    /// <summary>
    /// Read-only integrity scan of every pack entry: checksum, decompression, BLAKE3 of the content
    /// against its key, and index ↔ pack consistency. Reports one <see cref="StoreVerifyBucketReport"/>
    /// per bucket (empty buckets included, so progress can count to 8192). Never modifies the store.
    /// </summary>
    Task VerifyAsync(IProgress<StoreVerifyBucketReport> progress, CancellationToken cancellationToken)
        => throw new NotSupportedException("This chunk-store backend does not support verification.");

    /// <summary>
    /// Why the storage holding <paramref name="bucket"/> (<c>chunks/abc</c> or <c>fileDefs/abc</c>)
    /// cannot be trusted right now — for a folder store: the root, category or bucket directory is
    /// missing or empty — or <see langword="null"/> when it can. A read failure inside unavailable
    /// storage says nothing about whether the object is lost.
    /// </summary>
    string? WhyBucketUnavailable(string bucket) => null;

    /// <summary>Whether the index resolves <paramref name="hashHex"/> (no bytes are read).</summary>
    Task<bool> ContainsChunkAsync(string hashHex)
        => throw new NotSupportedException("This chunk-store backend does not support index lookups.");

    /// <summary>
    /// The chunks among <paramref name="hashes"/> the store cannot serve, decided without reading
    /// any chunk: not indexed, or indexed into a pack that is missing or too short. Damage inside an
    /// entry is not visible to this check.
    /// </summary>
    Task<IReadOnlyList<Hash32>> FindChunksNotStoredAsync(IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken)
        => throw new NotSupportedException("This chunk-store backend does not support index lookups.");

    /// <summary>
    /// The file definitions among <paramref name="hashes"/> the store cannot serve, decided the same
    /// way as <see cref="FindChunksNotStoredAsync"/>. An entry a garbage-collection reclaim has
    /// condemned counts as not stored.
    /// </summary>
    Task<IReadOnlyList<Hash32>> FindFileDefinitionsNotStoredAsync(IReadOnlyCollection<Hash32> hashes, CancellationToken cancellationToken)
        => throw new NotSupportedException("This chunk-store backend does not support index lookups.");

    /// <summary>
    /// Replaces the stored file definition for the file <paramref name="recordBlob"/> describes,
    /// although the stored one is intact as bytes. Only for a caller that has proven the stored
    /// definition does not reassemble to its file and that <paramref name="recordBlob"/> does.
    /// </summary>
    /// <returns>Whether a new entry was written.</returns>
    Task<bool> ReplaceFileDefinitionAsync(ReadOnlyMemory<byte> recordBlob, string reason)
        => throw new NotSupportedException("This chunk-store backend cannot replace a stored file definition.");

    Task<Dictionary<string, object>> GetStorageStatsAsync();

    /// <summary>
    /// The online garbage collector for this backend, or <see langword="null"/> when the backend
    /// cannot support one. A backend that cannot uphold the guarantees documented on
    /// <see cref="IChunkStoreGarbageCollector"/> must return <see langword="null"/> rather than a
    /// partial implementation: no collection is always preferable to unsafe collection.
    /// </summary>
    IChunkStoreGarbageCollector? GarbageCollector => null;
}