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

using CliFx;
using CliFx.Activation;

namespace BinStash.Cli.Converters;

/// <summary>
/// Converts an enum-typed option, rejecting unknown names and undefined numbers with a usage
/// error that lists the valid choices. CliFx's built-in enum converter lets <see cref="Enum.Parse{TEnum}(string, bool)"/>
/// throw a bare <see cref="ArgumentException"/>, which surfaces as an "ERROR" banner with an
/// exception type, and it accepts any integer whether or not the enum defines it.
/// </summary>
/// <remarks>Use on every enum option: <c>Converter = typeof(EnumConverter&lt;TEnum&gt;)</c>.</remarks>
public class EnumConverter<TEnum> : ScalarInputConverter<TEnum> where TEnum : struct, Enum
{
    public override TEnum Convert(string? rawValue) => EnumOptionParser.Parse<TEnum>(rawValue);
}

/// <summary>
/// <see cref="EnumConverter{TEnum}"/> for optional (<c>TEnum?</c>) enum options.
/// </summary>
/// <remarks>Use on every nullable enum option: <c>Converter = typeof(NullableEnumConverter&lt;TEnum&gt;)</c>.</remarks>
public class NullableEnumConverter<TEnum> : ScalarInputConverter<TEnum?> where TEnum : struct, Enum
{
    public override TEnum? Convert(string? rawValue) =>
        string.IsNullOrEmpty(rawValue) ? null : EnumOptionParser.Parse<TEnum>(rawValue);
}

internal static class EnumOptionParser
{
    // The generic Enum APIs used here are AOT- and trim-safe: they need no reflection over TEnum.
    public static TEnum Parse<TEnum>(string? rawValue) where TEnum : struct, Enum
    {
        if (!string.IsNullOrWhiteSpace(rawValue) &&
            Enum.TryParse<TEnum>(rawValue.Trim(), ignoreCase: true, out var value) &&
            Enum.IsDefined(value))
        {
            return value;
        }

        throw new CommandException(
            $"Invalid value '{rawValue}'. Valid choices: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }
}
