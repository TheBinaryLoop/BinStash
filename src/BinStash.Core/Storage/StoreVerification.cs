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

namespace BinStash.Core.Storage;

/// <summary>Kinds of problem a store verification reports.</summary>
public static class StoreVerifyFindingKinds
{
    /// <summary>The index points at bytes that are not a valid entry (rot, torn write). The object is unreadable.</summary>
    public const string CorruptObject = "CorruptObject";

    /// <summary>The index points at a pack or offset that does not exist. The object is unreadable.</summary>
    public const string MissingObject = "MissingObject";

    /// <summary>The index points at a valid entry whose content does not hash to the key: a read serves the wrong bytes.</summary>
    public const string MisdirectedObject = "MisdirectedObject";

    /// <summary>Damaged bytes in a pack that no index entry references (garbage from a crash, or a lost object).</summary>
    public const string DamagedRange = "DamagedRange";

    /// <summary>
    /// A torn tail after the last valid entry of the append pack, already scheduled to be cut before the
    /// bucket's next write (crash damage that holds no object). Reported, but not a verification failure.
    /// </summary>
    public const string PendingTailRepair = "PendingTailRepair";

    /// <summary>A valid pack entry whose payload cannot be keyed (e.g. a pre-LSM file definition).</summary>
    public const string UnkeyableEntry = "UnkeyableEntry";

    /// <summary>The bucket's index is known to be incomplete; see <see cref="IChunkStoreStorage.DegradedBuckets"/>.</summary>
    public const string DegradedBucket = "DegradedBucket";

    /// <summary>The bucket could not be read at all (I/O error); nothing in it was verified.</summary>
    public const string UnreadableBucket = "UnreadableBucket";
}

/// <summary>
/// One problem found by a store verification.
/// </summary>
/// <param name="Bucket"><c>chunks/abc</c> or <c>fileDefs/abc</c>.</param>
/// <param name="Kind">One of <see cref="StoreVerifyFindingKinds"/>.</param>
/// <param name="ObjectHash">BLAKE3 key of the affected object, when known.</param>
/// <param name="Location"><c>pack@offset+length</c>, when it applies.</param>
/// <param name="Detail">What exactly is wrong.</param>
public sealed record StoreVerifyFinding(string Bucket, string Kind, string? ObjectHash, string? Location, string Detail)
{
    /// <summary>Whether an indexed object is unreadable or would be served wrong — the findings that break releases.</summary>
    public bool AffectsObject => Kind is StoreVerifyFindingKinds.CorruptObject or StoreVerifyFindingKinds.MissingObject or StoreVerifyFindingKinds.MisdirectedObject;

    public override string ToString()
        => $"{Kind} {Bucket}{(Location is null ? "" : $" {Location}")}{(ObjectHash is null ? "" : $" object {ObjectHash}")}: {Detail}";
}

/// <summary>What verifying one bucket found.</summary>
/// <param name="Bucket"><c>chunks/abc</c> or <c>fileDefs/abc</c>.</param>
/// <param name="EntriesVerified">Pack entries read, checksum-verified and re-hashed.</param>
/// <param name="BytesVerified">Pack bytes read.</param>
/// <param name="Findings">Problems, empty for a healthy bucket.</param>
public sealed record StoreVerifyBucketReport(string Bucket, long EntriesVerified, long BytesVerified, IReadOnlyList<StoreVerifyFinding> Findings);
