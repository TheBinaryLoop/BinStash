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

using BinStash.Server.Endpoints;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace BinStash.Server.Tests.Setup;

public sealed class SetupDefaultsSpecs
{
    [Fact]
    public void Default_DoesNotOverrideAValueFromAHigherPrioritySource()
    {
        // Lowest priority first, like the DB provider Program.cs inserts at index 0; the operator's
        // value comes from a later source, as Email__Provider from the environment does.
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>());
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Email:Provider"] = "Smtp" });

        SetupEndpoints.SetDefaultIfUnset(config, "Email:Provider", "None");

        config["Email:Provider"].Should().Be("Smtp");
        // Nothing was written anywhere — not even into the lowest-priority source, where it would
        // resurface as soon as the operator's value is removed.
        foreach (var provider in ((IConfigurationRoot)config).Providers)
            if (provider.TryGet("Email:Provider", out var value))
                value.Should().Be("Smtp");
    }

    [Fact]
    public void Default_IsWrittenWhenNothingIsConfigured()
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>());

        SetupEndpoints.SetDefaultIfUnset(config, "Email:Provider", "None");

        config["Email:Provider"].Should().Be("None");
    }

    [Fact]
    public void Default_ReplacesABlankValue()
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Instance:Mode"] = " " });

        SetupEndpoints.SetDefaultIfUnset(config, "Instance:Mode", "SelfHosted");

        config["Instance:Mode"].Should().Be("SelfHosted");
    }
}
