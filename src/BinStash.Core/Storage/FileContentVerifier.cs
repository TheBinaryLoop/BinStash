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

namespace BinStash.Core.Storage;

/// <summary>
/// Incrementally hashes a file as it is reassembled from its chunks and checks the result
/// against the file's content address and length.
/// </summary>
/// <remarks>
/// Verifying each chunk proves every piece is the piece that was asked for; it does not prove the
/// file definition listed the right pieces, in the right order, or all of them. Only hashing the
/// reassembled bytes does that.
/// </remarks>
public sealed class FileContentVerifier : IDisposable
{
    private Blake3.Hasher _hasher = Blake3.Hasher.New();
    private bool _disposed;

    public FileContentVerifier(Hash32 expectedHash, long expectedLength, string? description = null)
    {
        ExpectedHash = expectedHash;
        ExpectedLength = expectedLength;
        Description = description;
    }

    public Hash32 ExpectedHash { get; }
    public long ExpectedLength { get; }

    /// <summary>Optional human-readable name for error messages, e.g. the path being served.</summary>
    public string? Description { get; }

    /// <summary>Bytes appended so far.</summary>
    public long BytesSeen { get; private set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasher.Update(data);
        BytesSeen += data.Length;
    }

    /// <summary>Finishes the hash and throws if the content is not the expected file.</summary>
    /// <exception cref="ContentIntegrityException">Length or hash differ from what was expected.</exception>
    public void Verify()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var subject = Description is null
            ? $"File {ExpectedHash.ToHexString()}"
            : $"File '{Description}' ({ExpectedHash.ToHexString()})";

        if (BytesSeen != ExpectedLength)
        {
            throw new ContentIntegrityException(ContentObjectKind.File, ExpectedHash, null,
                $"{subject} failed content verification: reassembled {BytesSeen} bytes, expected {ExpectedLength}.");
        }

        var actual = new Hash32(_hasher.Finalize().AsSpan());
        if (actual != ExpectedHash)
        {
            throw new ContentIntegrityException(ContentObjectKind.File, ExpectedHash, actual,
                $"{subject} failed content verification: reassembled content hashes to {actual.ToHexString()}.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _hasher.Dispose();
    }
}
