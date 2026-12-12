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

namespace BinStash.Cli.Commands;

/// <summary>
/// Process exit codes, so scripts can tell kinds of failure apart. Anything that did not do what
/// was asked exits non-zero.
/// </summary>
public static class CliExitCodes
{
    /// <summary>Generic failure.</summary>
    public const int Failure = 1;

    /// <summary>Content failed verification, or the server reports its stored data damaged or lost.</summary>
    public const int IntegrityFailure = 3;

    /// <summary>The repository, release or other object the command names does not exist.</summary>
    public const int NotFound = 4;
}
