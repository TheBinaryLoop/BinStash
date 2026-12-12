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
using BinStash.Core.Entities;

namespace BinStash.Core.Storage.Gc;

/// <summary>
/// Identifies one pack-store bucket: a category plus a three-hex-character prefix.
/// A store has 4096 prefixes per category.
/// </summary>
public readonly record struct GcBucketId(GcObjectCategory Category, string Prefix)
{
    public override string ToString() => $"{Category}/{Prefix}";
}

/// <summary>
/// What a bucket held at the instant a garbage-collection run started: every pack file that
/// existed then, with its length.
///
/// <para>
/// An entry was stored before the run started exactly when its pack is in this snapshot and it
/// lies below the length the pack had then. Packs are append-only, so bytes below that length
/// are the bytes that were there; anything appended later lies at or beyond it, and a pack
/// created later is not in the snapshot at all. Excluding those costs nothing (the next run
/// considers them) and needs no clock, lock or per-object timestamp.
/// </para>
/// <para>
/// This used to be a single position — the highest pack number and its length — on the
/// assumption that pack numbers grow with time. They do not: numbers are allocated lowest-free,
/// so after one seal and one compaction the bucket appends to a pack numbered below the highest
/// one, and every write made during the run compared as "before the watermark" (audit F08,
/// experiments E10/E10b). A per-pack snapshot does not depend on how numbers are handed out.
/// Pack numbers present in the snapshot cannot be reused while the run sweeps: a number is only
/// freed by a purge, which only a collection performs, after its sweep, and collections never
/// overlap on a store.
/// </para>
/// </summary>
public readonly record struct GcBucketWatermark
{
    private readonly IReadOnlyDictionary<int, long>? _packLengths;

    /// <param name="packLengths">Every non-retired pack of the bucket and its length at snapshot time.</param>
    public GcBucketWatermark(IReadOnlyDictionary<int, long> packLengths)
    {
        ArgumentNullException.ThrowIfNull(packLengths);
        _packLengths = packLengths;
    }

    /// <summary>An empty bucket: nothing can precede it, so nothing is ever a candidate.</summary>
    public static readonly GcBucketWatermark Empty = new(new Dictionary<int, long>());

    /// <summary>The packs captured and their lengths at snapshot time.</summary>
    public IReadOnlyDictionary<int, long> PackLengths => _packLengths ?? Empty._packLengths!;

    /// <summary>True when the bucket held no pack at all when the snapshot was taken.</summary>
    public bool IsEmpty => PackLengths.Count == 0;

    /// <summary>
    /// True when an entry at <paramref name="fileNo"/>/<paramref name="offset"/> was already
    /// stored when the run started, and so may be considered for collection.
    /// </summary>
    public bool Precedes(int fileNo, long offset)
        => PackLengths.TryGetValue(fileNo, out var length) && offset >= 0 && offset < length;

    public override string ToString()
        => IsEmpty ? "(empty)" : string.Join(", ", PackLengths.OrderBy(static p => p.Key).Select(static p => $"pack {p.Key} < {p.Value}"));
}

/// <summary>
/// One indexed object and where its bytes live.
/// </summary>
public readonly record struct GcObjectRef(Hash32 Hash, int FileNo, long Offset, int Length);

/// <summary>
/// What a bucket's reclaim pass actually did. All counts are physical, not logical.
/// </summary>
public sealed class GcReclaimResult
{
    /// <summary>Objects whose bytes were physically dropped.</summary>
    public List<Hash32> ReclaimedHashes { get; } = [];

    /// <summary>Bytes freed once the superseded pack files finish draining.</summary>
    public long ReclaimedBytes { get; set; }

    /// <summary>Pack files rewritten (their live entries copied forward).</summary>
    public int PacksCompacted { get; set; }

    /// <summary>Pack files that turned out to be entirely dead and were retired whole.</summary>
    public int PacksRetired { get; set; }

    /// <summary>
    /// Packs the pass tried and failed to rewrite, with the reason.
    ///
    /// <para>
    /// A failed compaction is not fatal — the tombstones survive and a later run retries — but it
    /// must not be silent. A pack that keeps failing is corruption or a full disk, and the
    /// symptom on its own is just "collection is not freeing anything".
    /// </para>
    /// </summary>
    public List<string> Warnings { get; } = [];

    /// <summary>
    /// Objects that were <em>not</em> reclaimed this pass — typically because their bytes sit
    /// in the pack the bucket is currently appending to, which is never rewritten. Their
    /// tombstones stay in place for a later run.
    /// </summary>
    public int DeferredObjects { get; set; }

    /// <summary>
    /// Append-target packs this pass sealed so that a later run may compact them.
    ///
    /// <para>
    /// Sealing frees nothing by itself. It is reported separately precisely because it is the
    /// step that turns a permanently deferred pack into an ordinary one: a run that seals and
    /// reclaims nothing is making progress, and looks identical to one that is stuck without
    /// this counter.
    /// </para>
    /// </summary>
    public int PacksSealed { get; set; }
}

/// <summary>
/// A stored release-definition package (<c>.rdef</c>) as seen by the collector.
/// </summary>
/// <param name="HashHex">BLAKE3 of the package bytes — its filename and its identity.</param>
/// <param name="Bytes">Size on disk.</param>
/// <param name="LastWriteUtc">
/// When the file was last written. Release packages are immutable once stored, so this doubles
/// as the creation time and is what keeps a package written moments ago — by a release row that
/// has not been committed yet — out of reach of the sweep.
/// </param>
public readonly record struct GcReleasePackageRef(string HashHex, long Bytes, DateTime LastWriteUtc);

/// <summary>
/// Outcome of deleting pack files that copy-forward compaction superseded.
/// </summary>
/// <param name="PacksDeleted">Pack files unlinked.</param>
/// <param name="BytesFreed">Bytes returned to the filesystem.</param>
/// <param name="PacksStillDraining">Pack files whose drain window has not elapsed yet.</param>
public readonly record struct GcPurgeResult(int PacksDeleted, long BytesFreed, int PacksStillDraining)
{
    /// <summary>
    /// Buckets whose purge was refused because their index is known to be incomplete
    /// (degraded). Nothing in them was deleted; they need an index rebuild first.
    /// </summary>
    public int BucketsRefused { get; init; }

    /// <summary>The refused buckets (<c>category/prefix</c>), for the run's warnings.</summary>
    public IReadOnlyList<string> RefusedBuckets { get; init; } = [];
}
