// Copyright (C) 2025-2026  Lukas Eßmann
//
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
//
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
//
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace BinStash.Server.GraphQL.Features.Users;

/// <summary>
/// Generates a password an instance admin can hand to a user out of band.
/// </summary>
/// <remarks>
/// The result always satisfies the configured <see cref="PasswordOptions"/>: it contains one
/// character of every class, is never shorter than the policy demands, and draws from enough
/// distinct characters. Ambiguous glyphs (0/O, 1/l/I) are left out because the password is
/// expected to be read off a screen and typed in by someone else.
/// </remarks>
public static class InitialPasswordGenerator
{
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Digits = "23456789";
    private const string Symbols = "!@#$%^&*-_=+?";

    /// <summary>Length used unless the policy asks for more.</summary>
    public const int DefaultLength = 20;

    public static string Generate(PasswordOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var length = Math.Max(DefaultLength, options.RequiredLength);
        var all = Lower + Upper + Digits + Symbols;
        var chars = new List<char>(length)
        {
            // One of each class regardless of policy: cheap, and it keeps the result valid if the
            // policy is tightened later without anyone revisiting this code.
            Pick(Lower),
            Pick(Upper),
            Pick(Digits),
            Pick(Symbols)
        };

        while (chars.Count < length)
            chars.Add(Pick(all));

        // RequiredUniqueChars can exceed what random filling happens to produce for short
        // lengths; top up with characters not yet used until the policy is met.
        while (chars.Distinct().Count() < options.RequiredUniqueChars)
        {
            var unused = all.Where(c => !chars.Contains(c)).ToArray();
            if (unused.Length == 0)
                break;
            chars.Add(unused[RandomNumberGenerator.GetInt32(unused.Length)]);
        }

        // Shuffle so the guaranteed class characters are not always at the front.
        var array = chars.ToArray();
        RandomNumberGenerator.Shuffle(array.AsSpan());
        return new string(array);
    }

    private static char Pick(string alphabet) => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
}
