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

using BinStash.Server.Configuration;
using BinStash.Server.Email.Providers;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Extensions.Configuration;

namespace BinStash.Server.Tests.Email;

/// <summary>
/// Validation and defaulting of the SMTP settings, plus the coupling between the keys the
/// instance-settings mutation writes (<c>Email:Smtp:*</c>) and the options the provider binds.
/// </summary>
public sealed class SmtpConnectionOptionsSpecs
{
    [Fact]
    public void Keys_written_by_the_mutation_bind_onto_the_smtp_settings()
    {
        // Same literal keys InstanceMutationService.SetEmailConfigAsync writes. If they drift,
        // saving succeeds and the UI redisplays the value, but the provider never sees it.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Provider"] = "Smtp",
                ["Email:Smtp:Host"] = "relay.internal",
                ["Email:Smtp:Port"] = "2525",
                ["Email:Smtp:Username"] = "binstash",
                ["Email:Smtp:Password"] = "secret",
                ["Email:Smtp:Security"] = "SslOnConnect",
            })
            .Build();

        var settings = new EmailSettings();
        configuration.GetSection("Email").Bind(settings);

        settings.Provider.Should().Be("Smtp");
        settings.Smtp.Should().NotBeNull();
        settings.Smtp!.Host.Should().Be("relay.internal");
        settings.Smtp.Port.Should().Be(2525);
        settings.Smtp.Username.Should().Be("binstash");
        settings.Smtp.Password.Should().Be("secret");
        settings.Smtp.Security.Should().Be("SslOnConnect");
        settings.Smtp.CheckCertificateRevocation.Should().BeTrue();
        settings.Smtp.TimeoutSeconds.Should().Be(30);
    }

    [Theory]
    [InlineData("None", SecureSocketOptions.None)]
    [InlineData("StartTls", SecureSocketOptions.StartTls)]
    [InlineData("SslOnConnect", SecureSocketOptions.SslOnConnect)]
    [InlineData("starttls", SecureSocketOptions.StartTls)]
    [InlineData(" SSLONCONNECT ", SecureSocketOptions.SslOnConnect)]
    [InlineData(null, SecureSocketOptions.StartTls)]
    [InlineData("", SecureSocketOptions.StartTls)]
    public void Security_values_offered_by_the_UI_map_to_MailKit_options(string? value, SecureSocketOptions expected)
    {
        SmtpConnectionOptions.ParseSecurity(value).Should().Be(expected);
    }

    [Theory]
    [InlineData("Auto")]
    [InlineData("StartTlsWhenAvailable")]
    [InlineData("1")]
    [InlineData("TLS")]
    public void Security_values_outside_the_supported_set_are_rejected(string value)
    {
        // Enum.Parse would accept these; StartTlsWhenAvailable (and its numeric value) can
        // silently downgrade to clear text, so they must fail loudly instead.
        var act = () => SmtpConnectionOptions.ParseSecurity(value);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*'{value}'*None, StartTls, SslOnConnect*");
    }

    [Theory]
    [InlineData("None", true)]
    [InlineData("starttls", true)]
    [InlineData("SslOnConnect", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("Auto", false)]
    [InlineData("2", false)]
    public void The_save_time_check_agrees_with_the_send_time_parser(string? value, bool supported)
    {
        SmtpConnectionOptions.IsSupportedSecurity(value).Should().Be(supported);

        var parse = () => SmtpConnectionOptions.ParseSecurity(value);
        if (supported)
            parse.Should().NotThrow();
        else
            parse.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("None", 25)]
    [InlineData("StartTls", 587)]
    [InlineData("SslOnConnect", 465)]
    [InlineData(null, 587)]
    public void An_unset_port_defaults_to_the_conventional_port_for_the_security_mode(string? security, int expectedPort)
    {
        var options = SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Security = security });

        options.Port.Should().Be(expectedPort);
    }

    [Fact]
    public void An_explicit_port_wins_over_the_default()
    {
        var options = SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Port = 1025, Security = "None" });

        options.Port.Should().Be(1025);
        options.Security.Should().Be(SecureSocketOptions.None);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_username_means_an_anonymous_relay_even_when_a_password_is_stored(string? username)
    {
        // The settings form never clears a saved password, so a stale one must not force a login.
        var options = SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Username = username, Password = "left-over" });

        options.RequiresAuthentication.Should().BeFalse();
        options.Username.Should().BeNull();
    }

    [Fact]
    public void A_username_turns_authentication_on()
    {
        var options = SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Username = " mailer ", Password = "pw" });

        options.RequiresAuthentication.Should().BeTrue();
        options.Username.Should().Be("mailer");
        options.Password.Should().Be("pw");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_missing_host_is_rejected(string? host)
    {
        var act = () => SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = host });

        act.Should().Throw<InvalidOperationException>().WithMessage("*host*");
    }

    [Fact]
    public void Missing_smtp_settings_are_rejected()
    {
        var act = () => SmtpConnectionOptions.FromSettings(null);

        act.Should().Throw<InvalidOperationException>().WithMessage("*host*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void A_port_outside_the_valid_range_is_rejected(int port)
    {
        var act = () => SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Port = port });

        act.Should().Throw<InvalidOperationException>().WithMessage("*port*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_non_positive_timeout_is_rejected(int seconds)
    {
        var act = () => SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", TimeoutSeconds = seconds });

        act.Should().Throw<InvalidOperationException>().WithMessage("*timeout*");
    }

    [Fact]
    public void Formatting_the_options_does_not_reveal_the_password()
    {
        var options = SmtpConnectionOptions.FromSettings(new SmtpSettings { Host = "relay", Username = "u", Password = "hunter2-secret" });

        options.ToString().Should().NotContain("hunter2-secret");
    }
}
