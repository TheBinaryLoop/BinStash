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

using BinStash.Core.Entities;
using BinStash.Infrastructure.Templates;
using BinStash.Server.Configuration;
using BinStash.Server.Email;
using BinStash.Server.Email.Providers;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests.Email;

/// <summary>
/// Provider selection in <see cref="EmailSenderImplementation"/>, driven through the same
/// configuration-then-reload path the instance-settings mutation uses, so the specs also cover
/// "a change saved in the UI applies without a restart".
/// </summary>
public sealed class EmailProviderSelectionSpecs : IDisposable
{
    private readonly IConfigurationRoot _configuration;
    private readonly ServiceProvider _services;

    public EmailProviderSelectionSpecs()
    {
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Provider"] = "Smtp",
                ["Email:Shared:FromEmail"] = "binstash@example.test",
                ["Email:Shared:SupportEmail"] = "support@example.test",
                ["Email:Smtp:Host"] = "relay.internal",
                ["Email:Smtp:Security"] = "None",
                ["Email:Brevo:ApiKey"] = "brevo-key",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.Configure<EmailSettings>(_configuration.GetSection("Email"));
        services.AddHttpClient<BrevoEmailProvider>();
        services.AddTransient<SmtpEmailProvider>();
        _services = services.BuildServiceProvider();
    }

    public void Dispose() => _services.Dispose();

    private EmailSenderImplementation CreateSender() => new(
        NullLogger<EmailSenderImplementation>.Instance,
        _services.GetRequiredService<IOptionsMonitor<EmailSettings>>(),
        new EmailTemplateRenderer(typeof(EmailTemplateRenderer).Assembly, "BinStash.Infrastructure"),
        _services);

    /// <summary>Writes keys and reloads, exactly as <c>InstanceMutationService.Apply</c> does.</summary>
    private void Save(params (string Key, string? Value)[] updates)
    {
        foreach (var (key, value) in updates)
            _configuration[key] = value;
        _configuration.Reload();
    }

    [Theory]
    [InlineData("Smtp")]
    [InlineData("smtp")]
    [InlineData("SMTP")]
    public void Smtp_selects_the_smtp_provider(string providerName)
    {
        Save(("Email:Provider", providerName));

        CreateSender().GetEmailProvider().Should().BeOfType<SmtpEmailProvider>();
    }

    [Fact]
    public void Brevo_still_selects_the_brevo_provider()
    {
        Save(("Email:Provider", "Brevo"));

        CreateSender().GetEmailProvider().Should().BeOfType<BrevoEmailProvider>();
    }

    [Fact]
    public void A_provider_change_applies_to_an_existing_sender_without_a_restart()
    {
        var sender = CreateSender();
        Save(("Email:Provider", "Brevo"));
        sender.GetEmailProvider().Should().BeOfType<BrevoEmailProvider>();

        Save(("Email:Provider", "Smtp"));

        sender.GetEmailProvider().Should().BeOfType<SmtpEmailProvider>();
    }

    [Fact]
    public void A_fixed_smtp_setting_applies_to_an_existing_sender_without_a_restart()
    {
        var sender = CreateSender();
        Save(("Email:Smtp:Security", "Bogus"));
        sender.Invoking(s => s.GetEmailProvider()).Should().Throw<InvalidOperationException>().WithMessage("*Bogus*");

        Save(("Email:Smtp:Security", "StartTls"));

        sender.GetEmailProvider().Should().BeOfType<SmtpEmailProvider>();
    }

    [Fact]
    public void Smtp_without_a_host_names_the_missing_setting()
    {
        Save(("Email:Smtp:Host", null));

        CreateSender().Invoking(s => s.GetEmailProvider())
            .Should().Throw<InvalidOperationException>().WithMessage("*Email:Smtp:Host*");
    }

    [Fact]
    public void Smtp_without_a_from_address_names_the_missing_setting()
    {
        // Previously the error joined the blank VALUES rather than the setting names, producing
        // "...missing: , " — useless as the providerError shown in the settings UI.
        Save(("Email:Shared:FromEmail", null));

        CreateSender().Invoking(s => s.GetEmailProvider())
            .Should().Throw<InvalidOperationException>().WithMessage("*Email:Shared:FromEmail*");
    }

    [Theory]
    [InlineData("None")]
    [InlineData("")]
    public void No_provider_is_reported_as_not_configured(string providerName)
    {
        Save(("Email:Provider", providerName));

        CreateSender().Invoking(s => s.GetEmailProvider())
            .Should().Throw<InvalidOperationException>().WithMessage("No email provider configured*");
    }

    public static TheoryData<string> SenderFlows => ["Confirmation", "ResetLink", "ResetCode", "Invitation"];

    [Theory]
    [MemberData(nameof(SenderFlows))]
    public async Task Every_flow_renders_its_template_and_reaches_the_transport(string flow)
    {
        // Point SMTP at a closed local port: a flow that gets as far as the transport fails with
        // the relay error, whereas a missing template fails before it. The password-reset flows
        // used to reference "PasswordReset*" templates that do not exist ("ResetPassword*" do).
        int closedPort;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            closedPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }
        Save(("Email:Smtp:Host", "127.0.0.1"), ("Email:Smtp:Port", closedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var sender = CreateSender();
        var user = new BinStashUser { FirstName = "Ada", LastName = "Lovelace", Email = "ada@example.test" };
        Func<Task> act = flow switch
        {
            "Confirmation" => () => sender.SendConfirmationLinkAsync(user, "ada@example.test", "https://binstash.test/confirm"),
            "ResetLink" => () => sender.SendPasswordResetLinkAsync(user, "ada@example.test", "https://binstash.test/reset"),
            "ResetCode" => () => sender.SendPasswordResetCodeAsync(user, "ada@example.test", "CODE123"),
            _ => () => sender.SendMemberInvitationEmailAsync(user, new Tenant { Name = "Pilot", Slug = "pilot" }, "bob@example.test", "https://binstash.test/join"),
        };

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"Failed to send email via SMTP relay 127.0.0.1:{closedPort}*");
    }

    [Fact]
    public void An_unknown_provider_is_rejected()
    {
        Save(("Email:Provider", "Carrier-Pigeon"));

        CreateSender().Invoking(s => s.GetEmailProvider())
            .Should().Throw<InvalidOperationException>().WithMessage("Unsupported email provider: Carrier-Pigeon");
    }
}
