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
using BinStash.Core.Serialization.Utils;

namespace BinStash.Infrastructure.Storage.Indexing;

/// <summary>
/// Parses a bucket's append log (<c>.log</c>) defensively.
///
/// <para>
/// A record is <c>[hash:32][fileNo:varint][offset:varint][length:varint]</c> with no checksum
/// and no framing, so a torn or zero-filled tail cannot be told apart from data by its bytes
/// alone. The parser therefore accepts a record only if it also makes sense against the bucket:
/// a non-zero hash, non-negative location, a length that can hold an entry header, and a byte
/// range that lies inside an existing pack. Parsing stops at the first record that fails any
/// of this, because everything after a tear is misaligned and would decode into plausible
/// garbage.
/// </para>
/// </summary>
internal static class IndexLogParser
{
    /// <summary>Upper bound on the encoded size of one record: hash + three zig-zag varints.</summary>
    internal const int MaxRecordSize = 32 + 5 + 10 + 5;

    /// <summary>The records accepted, the length of the valid prefix, and why parsing stopped early (if it did).</summary>
    /// <remarks><c>Rejected</c> is the well-formed record parsing stopped at, when it stopped for a semantic reason.</remarks>
    internal sealed record Result(List<(Hash32 Hash, IndexEntry Entry)> Records, long ValidLength, string? Problem, (Hash32 Hash, IndexEntry Entry)? Rejected = null);

    public static Result Parse(byte[] bytes, IReadOnlyDictionary<int, long> packLengths, int entryHeaderSize)
    {
        var records = new List<(Hash32, IndexEntry)>();
        long position = 0;
        string? problem = null;
        (Hash32, IndexEntry)? rejected = null;

        while (position < bytes.Length)
        {
            if (!TryReadRecord(bytes, position, out var hash, out var entry, out var recordLength, out problem))
                break;

            problem = Validate(hash, entry, packLengths, entryHeaderSize);
            if (problem is not null)
            {
                problem = $"record at offset {position}: {problem}";
                rejected = (hash, entry);
                break;
            }

            records.Add((hash, entry));
            position += recordLength;
        }

        return new Result(records, position, problem, rejected);
    }

    /// <summary>
    /// Whether the discarded tail of a log is what an interrupted append (or a log written ahead
    /// of its pack) leaves behind, as opposed to damage that may have hidden records of other
    /// packs. Benign means: all zero bytes (an extended-but-unwritten region after power loss),
    /// at most one partial record, or records that all point beyond the current end of the
    /// append pack (their bytes never became durable).
    /// </summary>
    public static bool IsBenignTail(ReadOnlySpan<byte> tail, int appendPack, long appendPackLength, int entryHeaderSize)
    {
        if (!tail.ContainsAnyExcept((byte)0))
            return true;

        var bytes = tail.ToArray();
        long position = 0;
        while (position < bytes.Length)
        {
            if (!TryReadRecord(bytes, position, out var hash, out var entry, out var recordLength, out _))
                return bytes.Length - position < MaxRecordSize; // one partial record at the very end

            var beyondEnd = entry.FileNo == appendPack
                            && entry.Offset >= 0
                            && entry.Length > entryHeaderSize
                            && entry.Offset + entry.Length > appendPackLength
                            && !IsZero(hash);
            if (!beyondEnd)
                return false;

            position += recordLength;
        }

        return true;
    }

    private static string? Validate(Hash32 hash, IndexEntry entry, IReadOnlyDictionary<int, long> packLengths, int entryHeaderSize)
    {
        if (IsZero(hash))
            return "all-zero hash (zero-filled or garbage bytes)";

        if (entry.FileNo < 0 || entry.Offset < 0)
            return $"negative location {entry.FileNo}@{entry.Offset}";

        if (entry.Length <= entryHeaderSize)
            return $"length {entry.Length} cannot hold an entry";

        if (!packLengths.TryGetValue(entry.FileNo, out var packLength))
            return $"pack {entry.FileNo} does not exist";

        if (entry.Offset + entry.Length > packLength)
            return $"range {entry.Offset}+{entry.Length} lies beyond the end of pack {entry.FileNo} ({packLength} bytes)";

        return null;
    }

    private static bool TryReadRecord(byte[] bytes, long position, out Hash32 hash, out IndexEntry entry, out long recordLength, out string? problem)
    {
        hash = default;
        entry = default;
        recordLength = 0;

        var remaining = bytes.Length - position;
        if (remaining < 32)
        {
            problem = $"incomplete record at offset {position} ({remaining} byte(s))";
            return false;
        }

        using var stream = new MemoryStream(bytes, writable: false) { Position = position };
        using var reader = new BinaryReader(stream);

        try
        {
            var hashBytes = reader.ReadBytes(32);
            var fileNo = VarIntUtils.ReadVarInt<int>(reader);
            var offset = VarIntUtils.ReadVarInt<long>(reader);
            var length = VarIntUtils.ReadVarInt<int>(reader);

            hash = new Hash32(hashBytes);
            entry = new IndexEntry(fileNo, offset, length);
            recordLength = stream.Position - position;
            problem = null;
            return true;
        }
        catch (EndOfStreamException)
        {
            problem = $"incomplete record at offset {position} ({remaining} byte(s))";
            return false;
        }
        catch (FormatException ex)
        {
            problem = $"malformed record at offset {position} ({ex.Message})";
            return false;
        }
    }

    private static bool IsZero(Hash32 hash)
    {
        Span<byte> bytes = stackalloc byte[32];
        hash.WriteBytes(bytes);
        return !bytes.ContainsAnyExcept((byte)0);
    }

    /// <summary>Appends one record in the log's wire format.</summary>
    public static void WriteRecord(BinaryWriter writer, Hash32 hash, int fileNo, long offset, int length)
    {
        writer.Write(hash.GetBytes());
        VarIntUtils.WriteVarInt(writer, fileNo);
        VarIntUtils.WriteVarInt(writer, offset);
        VarIntUtils.WriteVarInt(writer, length);
    }
}
