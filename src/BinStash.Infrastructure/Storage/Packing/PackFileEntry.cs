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

using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
using ZstdNet;

namespace BinStash.Infrastructure.Storage.Packing;

internal static class PackFileEntry
{
    private const int HeaderSize = 21;
    private const uint Magic = 0x4B505342; // "BSPK" little-endian
    private const byte Version = 1;

    private static readonly ThreadLocal<Compressor> CompressorPool = new(() => new Compressor());
    private static readonly ThreadLocal<Decompressor> DecompressorPool = new(() => new Decompressor());

    public static async Task<(long, int)> WriteAsync(Stream output, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var offset = output.Position;

        var compressedData = CompressData(data);
        var compressedDataChecksum = XxHash3.HashToUInt64(compressedData);
        var uncompressedLength = data.Length;
        var compressedLength = compressedData.Length;

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], Magic);
        header[4] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(header[5..9], (uint)uncompressedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header[9..13], (uint)compressedLength);
        BinaryPrimitives.WriteUInt64LittleEndian(header[13..21], compressedDataChecksum);

        await output.WriteAsync(header.ToArray(), ct).ConfigureAwait(false);
        await output.WriteAsync(compressedData.AsMemory(0, compressedLength), ct).ConfigureAwait(false);

        // Kept per your request. Note: this is not the strongest durability boundary by itself.
        await output.FlushAsync(ct).ConfigureAwait(false);

        return (offset, HeaderSize + compressedLength);
    }

    public static async Task<byte[]?> ReadAsync(Stream input, bool ignoreChecks = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        byte[] headerBuf = GC.AllocateUninitializedArray<byte>(HeaderSize);

        var read = await input.ReadAsync(headerBuf.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
        if (read == 0)
            return null;

        if (read != HeaderSize)
            throw new InvalidDataException("Incomplete header");

        var header = headerBuf.AsSpan();

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        if (!ignoreChecks && magic != Magic)
            throw new InvalidDataException("Bad magic");

        var version = header[4];
        if (!ignoreChecks && version != Version)
            throw new NotSupportedException($"Unsupported version {version}");

        var uncompressedLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[5..9]);
        var compressedLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[9..13]);
        var expectedChecksum = BinaryPrimitives.ReadUInt64LittleEndian(header[13..21]);

        var compressed = GC.AllocateUninitializedArray<byte>(compressedLength);

        var totalRead = 0;
        while (totalRead < compressedLength)
        {
            var r = await input.ReadAsync(compressed.AsMemory(totalRead, compressedLength - totalRead), ct).ConfigureAwait(false);
            if (r == 0)
                throw new EndOfStreamException("Unexpected EOF in pack file entry");

            totalRead += r;
        }

        if (!ignoreChecks)
        {
            var actualChecksum = XxHash3.HashToUInt64(compressed);
            if (actualChecksum != expectedChecksum)
                throw new InvalidDataException("Checksum mismatch – data corrupted");
        }

        var decompressed = DecompressData(compressed, uncompressedLength);

        if (!ignoreChecks && decompressed.Length != uncompressedLength)
            throw new InvalidDataException("Decompressed length mismatch – data corrupted");

        return decompressed;
    }

    public static async Task<byte[]?> ReadAtAsync(SafeFileHandle handle, long offset, bool ignoreChecks = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        byte[] headerBuf = GC.AllocateUninitializedArray<byte>(HeaderSize);

        var headerRead = await ReadExactlyAtOrEofAsync(handle, headerBuf.AsMemory(0, HeaderSize), offset, ct).ConfigureAwait(false);
        if (headerRead == 0)
            return null;

        if (headerRead != HeaderSize)
            throw new InvalidDataException("Incomplete header");

        var header = headerBuf.AsSpan();

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        if (!ignoreChecks && magic != Magic)
            throw new InvalidDataException("Bad magic");

        var version = header[4];
        if (!ignoreChecks && version != Version)
            throw new NotSupportedException($"Unsupported version {version}");

        var uncompressedLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[5..9]);
        var compressedLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[9..13]);
        var expectedChecksum = BinaryPrimitives.ReadUInt64LittleEndian(header[13..21]);

        var compressed = GC.AllocateUninitializedArray<byte>(compressedLength);

        var bodyRead = await ReadExactlyAtOrEofAsync(handle, compressed.AsMemory(0, compressedLength), offset + HeaderSize, ct).ConfigureAwait(false);
        if (bodyRead != compressedLength)
            throw new EndOfStreamException("Unexpected EOF in pack file entry");

        if (!ignoreChecks)
        {
            var actualChecksum = XxHash3.HashToUInt64(compressed);
            if (actualChecksum != expectedChecksum)
                throw new InvalidDataException("Checksum mismatch – data corrupted");
        }

        var decompressed = DecompressData(compressed, uncompressedLength);

        if (!ignoreChecks && decompressed.Length != uncompressedLength)
            throw new InvalidDataException("Decompressed length mismatch – data corrupted");

        return decompressed;
    }

    public static int ReadUncompressedLength(SafeFileHandle handle, long offset)
    {
        Span<byte> buf = stackalloc byte[9];

        var totalRead = 0;
        while (totalRead < buf.Length)
        {
            var bytesRead = RandomAccess.Read(handle, buf[totalRead..], offset + totalRead);
            if (bytesRead == 0)
                throw new EndOfStreamException("Unexpected EOF while reading pack header.");

            totalRead += bytesRead;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(buf[..4]);
        if (magic != Magic)
            throw new InvalidDataException("Bad magic");

        var version = buf[4];
        if (version != Version)
            throw new NotSupportedException($"Unsupported version {version}");

        return (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[5..9]);
    }

    public static async IAsyncEnumerable<(long Offset, int Length, byte[] Data)> ReadAllEntriesAsync(Stream input, bool ignoreChecks = false, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        while (true)
        {
            var offset = input.Position;

            var entry = await ReadAsync(input, ignoreChecks, ct).ConfigureAwait(false);
            if (entry == null)
                yield break;

            var length = (int)(input.Position - offset);
            yield return (offset, length, entry);
        }
    }

    // -----------------------------------------------------------------------
    // Tolerant scanning
    //
    // The readers above trust the header: a corrupt compressed length makes them allocate
    // whatever it says and read past the entry, and the first bad entry ends the whole pass.
    // That is right for reading one entry the index points at, and wrong for anything that has
    // to walk a pack which may be damaged — tail validation after a crash, index rebuild,
    // verification. Those use the methods below, which bound every length by the file before
    // allocating, separate "these bytes are not a valid entry" (a result) from "the file could
    // not be read" (an exception), and resynchronise on the next valid entry after damage.

    /// <summary>Size of the fixed entry header that precedes the compressed payload.</summary>
    internal const int EntryHeaderSize = HeaderSize;

    /// <summary>
    /// Validates the entry starting at <paramref name="offset"/> without trusting anything it
    /// says: magic, version, both lengths bounded by <paramref name="fileEnd"/>, checksum and —
    /// when <paramref name="decompress"/> is set — the decompressed length.
    /// </summary>
    /// <returns>
    /// A probe that is either valid (with the entry's total length and, when decompressed, its
    /// payload) or invalid with a human-readable reason. Damage is reported, never thrown;
    /// genuine I/O failures (sharing violations, device errors) propagate as exceptions so a
    /// caller can never mistake an unreadable file for a corrupt one.
    /// </returns>
    internal static async Task<PackEntryProbe> ProbeAtAsync(SafeFileHandle handle, long offset, long fileEnd, bool decompress, CancellationToken ct = default)
    {
        var remaining = fileEnd - offset;
        if (remaining < HeaderSize)
            return PackEntryProbe.Invalid($"incomplete header ({remaining} of {HeaderSize} bytes before end of file)");

        var header = new byte[HeaderSize];
        var headerRead = await ReadExactlyAtOrEofAsync(handle, header, offset, ct).ConfigureAwait(false);
        if (headerRead != HeaderSize)
            return PackEntryProbe.Invalid($"incomplete header ({headerRead} of {HeaderSize} bytes readable)");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != Magic)
            return PackEntryProbe.Invalid($"bad magic 0x{magic:X8}");

        if (header[4] != Version)
            return PackEntryProbe.Invalid($"unsupported entry version {header[4]}");

        var uncompressedLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(5, 4));
        var compressedLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(9, 4));
        var expectedChecksum = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(13, 8));

        if (uncompressedLength > int.MaxValue)
            return PackEntryProbe.Invalid($"uncompressed length {uncompressedLength} out of range");

        if (compressedLength > remaining - HeaderSize)
            return PackEntryProbe.Invalid($"entry claims {compressedLength} payload bytes but only {remaining - HeaderSize} remain before end of file");

        var compressed = GC.AllocateUninitializedArray<byte>((int)compressedLength);
        var bodyRead = await ReadExactlyAtOrEofAsync(handle, compressed, offset + HeaderSize, ct).ConfigureAwait(false);
        if (bodyRead != compressed.Length)
            return PackEntryProbe.Invalid($"payload truncated ({bodyRead} of {compressed.Length} bytes readable)");

        if (XxHash3.HashToUInt64(compressed) != expectedChecksum)
            return PackEntryProbe.Invalid("checksum mismatch");

        var totalLength = HeaderSize + (int)compressedLength;
        if (!decompress)
            return PackEntryProbe.Valid(totalLength, null);

        byte[] data;
        try
        {
            data = DecompressData(compressed, (int)uncompressedLength);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return PackEntryProbe.Invalid($"decompression failed ({ex.GetType().Name}: {ex.Message})");
        }

        return data.Length != uncompressedLength
            ? PackEntryProbe.Invalid($"decompressed to {data.Length} bytes, header says {uncompressedLength}")
            : PackEntryProbe.Valid(totalLength, data);
    }

    /// <summary>
    /// Walks <c>[start, end)</c> of a pack and yields every valid entry and every damaged range
    /// in file order. After a damaged entry the scan resumes at the next offset that holds a
    /// complete, checksum-valid entry — it never skips by a length read from damaged bytes — so
    /// damage costs exactly the bytes that are damaged and nothing after them.
    /// </summary>
    internal static async IAsyncEnumerable<PackScanItem> ScanAsync(
        SafeFileHandle handle, long start, long end, bool decompress,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var position = start;
        while (position < end)
        {
            ct.ThrowIfCancellationRequested();

            var probe = await ProbeAtAsync(handle, position, end, decompress, ct).ConfigureAwait(false);
            if (probe.IsValid)
            {
                yield return new PackScanItem(position, probe.Length, probe.Data, null);
                position += probe.Length;
                continue;
            }

            var next = await FindNextValidEntryAsync(handle, position + 1, end, ct).ConfigureAwait(false);
            var badEnd = next < 0 ? end : next;
            yield return new PackScanItem(position, badEnd - position, null, probe.Problem);
            position = badEnd;
        }
    }

    /// <summary>
    /// The offset of the first complete, checksum-valid entry at or after <paramref name="from"/>,
    /// or -1 when there is none before <paramref name="end"/>.
    /// </summary>
    internal static async Task<long> FindNextValidEntryAsync(SafeFileHandle handle, long from, long end, CancellationToken ct = default)
    {
        const int blockSize = 64 * 1024;
        var magicBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(magicBytes, Magic);

        var buffer = new byte[blockSize + 3];
        var blockStart = from;

        while (blockStart < end)
        {
            ct.ThrowIfCancellationRequested();

            var want = (int)Math.Min(buffer.Length, end - blockStart);
            var read = await ReadExactlyAtOrEofAsync(handle, buffer.AsMemory(0, want), blockStart, ct).ConfigureAwait(false);
            if (read < 4)
                return -1;

            var searchFrom = 0;
            while (true)
            {
                var hit = buffer.AsSpan(searchFrom, read - searchFrom).IndexOf(magicBytes);
                if (hit < 0)
                    break;

                var candidate = blockStart + searchFrom + hit;
                var probe = await ProbeAtAsync(handle, candidate, end, decompress: false, ct).ConfigureAwait(false);
                if (probe.IsValid)
                    return candidate;

                searchFrom += hit + 1;
            }

            // Overlap by three bytes so a magic straddling two blocks is still found.
            if (blockStart + read >= end)
                return -1;

            blockStart += read - 3;
        }

        return -1;
    }

    private static byte[] CompressData(ReadOnlyMemory<byte> data)
    {
        return CompressorPool.Value!.Wrap(data.Span);
    }

    private static byte[] DecompressData(byte[] compressedData, int expectedUncompressedLength)
    {
        return DecompressorPool.Value!.Unwrap(compressedData, expectedUncompressedLength);
    }

    private static async Task<int> ReadExactlyAtOrEofAsync(SafeFileHandle handle, Memory<byte> buffer, long offset, CancellationToken ct)
    {
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer[totalRead..], offset + totalRead, ct).ConfigureAwait(false);

            if (read == 0)
                return totalRead;

            totalRead += read;
        }

        return totalRead;
    }
}

/// <summary>Outcome of validating one pack entry in place.</summary>
/// <param name="IsValid">Whether the bytes form a complete, checksum-valid entry.</param>
/// <param name="Length">Total entry length (header plus payload) when valid.</param>
/// <param name="Data">The decompressed payload, when requested and valid.</param>
/// <param name="Problem">Why the bytes are not a valid entry, when invalid.</param>
internal readonly record struct PackEntryProbe(bool IsValid, int Length, byte[]? Data, string? Problem)
{
    public static PackEntryProbe Valid(int length, byte[]? data) => new(true, length, data, null);
    public static PackEntryProbe Invalid(string problem) => new(false, 0, null, problem);
}

/// <summary>
/// One step of a tolerant pack scan: either a valid entry (<see cref="Problem"/> is null) or a
/// damaged byte range that could not be read as an entry.
/// </summary>
internal readonly record struct PackScanItem(long Offset, long Length, byte[]? Data, string? Problem)
{
    public bool IsValid => Problem is null;
}
