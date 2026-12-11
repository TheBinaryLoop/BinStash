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

/// <summary>
/// Thrown when a lookup misses in a part of the store whose index is known to be incomplete right
/// now — an index segment that exists on disk could not be loaded (a sharing violation from an
/// antivirus or backup agent, or a damaged segment awaiting a rebuild).
/// </summary>
/// <remarks>
/// A miss there says nothing about whether the object is stored: it may well be indexed by the
/// segment that did not load. Deliberately an <see cref="IOException"/> and not a
/// <see cref="KeyNotFoundException"/>: a download does not remove the object's catalogue row on it,
/// the index-only checks of publish negotiation do not report the object missing, and the GC mark
/// phase aborts instead of treating the object as absent. The one exception is the ingest
/// validator, which asks the client to upload such a chunk again so that a publish is not blocked
/// until a rebuild; that stores a harmless second copy.
/// </remarks>
public sealed class IncompleteIndexException : IOException
{
    public IncompleteIndexException(string message)
        : base(message)
    {
    }
}