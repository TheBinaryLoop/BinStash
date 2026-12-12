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

/// <summary>The kind of content-addressed object whose bytes failed verification.</summary>
public enum ContentObjectKind
{
    Chunk,
    FileDefinition,
    File
}

/// <summary>
/// Thrown when bytes read from (or about to be written to) the store do not hash to the
/// content address they are supposed to have.
/// </summary>
/// <remarks>
/// This is distinct from a pack-entry checksum failure: the xxHash3 checksum only proves an entry
/// is intact, not that it is the entry that was asked for. A misdirected index entry, a pack
/// restored from the wrong backup, or a client that lied about a hash all produce entries whose
/// checksum is fine and whose content is wrong. Serving those bytes would hand someone another
/// file's content without an error, so every consumer must treat this as fatal for the request.
/// Deliberately not an <see cref="IOException"/> or a not-found exception: nothing that tolerates
/// a missing object (the garbage collector's mark phase, for one) may swallow it.
/// </remarks>
public sealed class ContentIntegrityException : Exception
{
    public ContentIntegrityException(ContentObjectKind kind, Hash32 expected, Hash32? actual, string message)
        : base(message)
    {
        Kind = kind;
        Expected = expected;
        Actual = actual;
    }

    /// <summary>What was being verified.</summary>
    public ContentObjectKind Kind { get; }

    /// <summary>The content address that was requested or claimed.</summary>
    public Hash32 Expected { get; }

    /// <summary>The hash the bytes actually have, when it was computed.</summary>
    public Hash32? Actual { get; }
}
