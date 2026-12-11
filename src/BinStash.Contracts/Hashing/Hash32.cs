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
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BinStash.Contracts.Hashing;

[JsonConverter(typeof(Hash32TypeConverter))]
public readonly struct Hash32 : IEquatable<Hash32>, IComparable<Hash32>
{
    /// <summary>Size of the hash in bytes.</summary>
    public const int Size = 32;

    private readonly ulong _h0, _h1, _h2, _h3; // pack 32 bytes into 4x ulong

    public Hash32(byte[] bytes) : this(bytes.AsSpan())
    {
    }

    
    public Hash32(ReadOnlySpan<byte> bytes)
    {
        /* pack 4*8 little-endian */
        if (bytes.Length != 32) throw new ArgumentException("Hash32 must be 32 bytes");
        _h0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[0..8]);
        _h1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..16]);
        _h2 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..24]);
        _h3 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..32]);
    }
    
    /// <summary>Parses 64 hexadecimal characters (either case).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="hex"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="hex"/> is not 64 characters long.</exception>
    /// <exception cref="FormatException"><paramref name="hex"/> contains a character that is not hexadecimal.</exception>
    /// <remarks>
    /// Input that does not parse is an error, never a partly zeroed hash: a hash that looks valid
    /// but is not the one asked for would address someone else's data. Code handling untrusted
    /// input should use <see cref="TryParse"/>.
    /// </remarks>
    public static Hash32 FromHexString(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        if (hex.Length != 64) throw new ArgumentException("Hash32 hex string must be 64 characters", nameof(hex));
        if (!TryParse(hex, out var hash))
            throw new FormatException($"'{hex}' is not a valid hash: it must be 64 hexadecimal characters.");
        return hash;
    }

    /// <summary>Parses 64 hexadecimal characters (either case); <c>false</c> for anything else.</summary>
    public static bool TryParse([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? hex, out Hash32 hash)
    {
        hash = default;
        if (hex is null || hex.Length != 64)
            return false;

        Span<byte> bytes = stackalloc byte[32];
        if (Convert.FromHexString(hex, bytes, out var consumed, out var written) != System.Buffers.OperationStatus.Done
            || consumed != 64 || written != 32)
        {
            return false;
        }

        hash = new Hash32(bytes);
        return true;
    }
    
    public static bool operator ==(Hash32 left, Hash32 right) => left.Equals(right);
    public static bool operator !=(Hash32 left, Hash32 right) => !left.Equals(right);
    
    public override bool Equals(object? obj) => obj is Hash32 other && Equals(other);
    
    public bool Equals(Hash32 other) => _h0 == other._h0 && _h1 == other._h1 && _h2 == other._h2 && _h3 == other._h3;
    public int CompareTo(Hash32 other)
    {
        var c = _h0.CompareTo(other._h0);
        if (c != 0) return c;
        c = _h1.CompareTo(other._h1);
        if (c != 0) return c;
        c = _h2.CompareTo(other._h2);
        if (c != 0) return c;
        return _h3.CompareTo(other._h3);
    }

    public override int GetHashCode() => HashCode.Combine(_h0,_h1,_h2,_h3);
    
    public void WriteBytes(Span<byte> destination)
    {
        if (destination.Length < 32) throw new ArgumentException("Destination too small", nameof(destination));

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], _h0);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], _h1);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], _h2);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], _h3);
    }
    
    public byte[] GetBytes()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(32);
        WriteBytes(bytes);
        return bytes;
    }
    
    public string ToHexString()
    {
        Span<byte> bytes = stackalloc byte[32];
        WriteBytes(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}

public sealed class Hash32TypeConverter : JsonConverter<Hash32>
{
    public override Hash32 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var hex = reader.GetString();
        if (hex == null) throw new JsonException("Expected string for Hash32");

        // A JsonException is what turns malformed input into a 400 instead of a 500.
        if (!Hash32.TryParse(hex, out var hash))
            throw new JsonException("A hash must be 64 hexadecimal characters.");
        return hash;
    }

    public override void Write(Utf8JsonWriter writer, Hash32 value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToHexString());
    }
}
