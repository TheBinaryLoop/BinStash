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

using BinStash.Server.Services.ChunkStores;
using FluentAssertions;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>
/// A release whose definition is missing or corrupt references an unknowable set of objects.
/// Collection must then refuse the whole store — and say which releases are the reason, all of
/// them at once, so an operator does not discover them one failed run at a time.
/// </summary>
public class GcUnreadableReleaseSpecs
{
    [Fact]
    public void No_unreadable_releases_lets_the_run_proceed()
    {
        var act = () => ChunkStoreGcService.ThrowIfUnreadableReleases([]);

        act.Should().NotThrow();
    }

    [Fact]
    public void Every_unreadable_release_is_named_in_the_one_refusal()
    {
        var act = () => ChunkStoreGcService.ThrowIfUnreadableReleases(
            ["Release '1.0' is missing its definition.", "Release '2.0' failed its integrity check."]);

        act.Should().Throw<GcAbortedException>()
            .Which.Message.Should()
            .Contain("2 release(s)")
            .And.Contain("'1.0'")
            .And.Contain("'2.0'")
            .And.Contain("Refusing to collect anything on this chunk store");
    }

    [Fact]
    public void A_long_list_is_capped_but_counted()
    {
        var reasons = Enumerable.Range(0, 50).Select(i => $"release-{i:D2} unreadable").ToList();

        var act = () => ChunkStoreGcService.ThrowIfUnreadableReleases(reasons);

        var message = act.Should().Throw<GcAbortedException>().Which.Message;
        message.Should().Contain("50 release(s)").And.Contain("release-19").And.Contain("(and 30 more)");
        message.Should().NotContain("release-20");
    }
}
