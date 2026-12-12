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

using BinStash.Cli.Converters;
using CliFx;
using FluentAssertions;

namespace BinStash.Cli.Tests.Converters;

public class EnumConverterTests
{
    public enum Colour
    {
        Red = 1,
        Green = 2,
        DarkBlue = 5,
    }

    [Theory]
    [InlineData("Red", Colour.Red)]
    [InlineData("red", Colour.Red)]
    [InlineData("  DARKBLUE ", Colour.DarkBlue)]
    [InlineData("2", Colour.Green)]
    public void Valid_names_and_defined_numbers_convert(string raw, Colour expected)
        => new EnumConverter<Colour>().Convert(raw).Should().Be(expected);

    [Theory]
    [InlineData("Purple")]
    [InlineData("3")]          // a number the enum does not define
    [InlineData("-1")]
    [InlineData("Red,Green")]  // a flags-style combination is not a single choice
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Anything_else_is_a_usage_error_listing_the_choices(string? raw)
    {
        var act = () => new EnumConverter<Colour>().Convert(raw);

        act.Should().Throw<CommandException>()
            .Which.Message.Should().Contain("Valid choices: Red, Green, DarkBlue");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Nullable_converter_maps_no_value_to_null(string? raw)
        => new NullableEnumConverter<Colour>().Convert(raw).Should().BeNull();

    [Fact]
    public void Nullable_converter_converts_and_rejects_like_the_plain_one()
    {
        new NullableEnumConverter<Colour>().Convert("green").Should().Be(Colour.Green);

        var act = () => new NullableEnumConverter<Colour>().Convert("7");
        act.Should().Throw<CommandException>();
    }
}
