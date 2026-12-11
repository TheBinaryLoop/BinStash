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

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BinStash.Server.Email.Providers;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BinStash.Server.Tests.Email;

/// <summary>
/// Failure behaviour of <see cref="SmtpEmailProvider"/> against local sockets: the error an
/// admin sees must name the relay, and a stalled relay must not hold a request open.
/// </summary>
public sealed class SmtpEmailProviderSpecs
{
    private static SmtpEmailProvider CreateProvider(int port, TimeSpan timeout)
    {
        var provider = new SmtpEmailProvider(NullLogger<SmtpEmailProvider>.Instance);
        provider.Setup(new SmtpConnectionOptions
        {
            Host = "127.0.0.1",
            Port = port,
            Security = SecureSocketOptions.None,
            Timeout = timeout,
        });
        return provider;
    }

    private static Task Send(SmtpEmailProvider provider, CancellationToken cancellationToken = default)
        => provider.SendEmailAsync("BinStash", "binstash@example.test", "someone@example.test", "subject", "<p>body</p>", "support@example.test", cancellationToken);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Sending_before_setup_is_rejected()
    {
        var provider = new SmtpEmailProvider(NullLogger<SmtpEmailProvider>.Instance);

        var act = () => Send(provider, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not set up*");
    }

    [Fact]
    public async Task An_unreachable_relay_fails_with_an_error_naming_the_relay()
    {
        var port = FreePort();
        var provider = CreateProvider(port, TimeSpan.FromSeconds(10));

        var act = () => Send(provider, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"Failed to send email via SMTP relay 127.0.0.1:{port}*")
            .WithInnerException<SocketException>();
    }

    [Fact]
    public async Task A_relay_that_never_answers_times_out_instead_of_hanging()
    {
        // Accepts the TCP connection but never sends the 220 greeting.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var provider = CreateProvider(port, TimeSpan.FromSeconds(1));

        var stopwatch = Stopwatch.StartNew();
        var act = () => Send(provider, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage($"*127.0.0.1:{port}*timed out*");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Caller_cancellation_is_reported_as_cancellation_not_as_a_timeout()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var provider = CreateProvider(port, TimeSpan.FromSeconds(30));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        var act = () => Send(provider, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_relay_that_refuses_the_recipient_fails_the_send()
    {
        // Minimal scripted SMTP server: greets, accepts EHLO and MAIL FROM, then refuses RCPT TO
        // the way an internal relay without relaying rights for the sender does.
        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        var port = ((IPEndPoint)relay.LocalEndpoint).Port;
        var ct = TestContext.Current.CancellationToken;

        var server = Task.Run(async () =>
        {
            using var socket = await relay.AcceptTcpClientAsync(ct);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };

            await writer.WriteLineAsync("220 fake.relay ESMTP");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                var command = line.Split(' ', 2)[0].ToUpperInvariant();
                switch (command)
                {
                    case "EHLO": await writer.WriteLineAsync("250 fake.relay"); break;
                    case "MAIL": await writer.WriteLineAsync("250 2.1.0 Ok"); break;
                    case "RCPT": await writer.WriteLineAsync("554 5.7.1 Relay access denied"); break;
                    case "RSET": await writer.WriteLineAsync("250 2.0.0 Ok"); break;
                    case "QUIT": await writer.WriteLineAsync("221 2.0.0 Bye"); return;
                    default: await writer.WriteLineAsync("502 5.5.2 Command not recognized"); break;
                }
            }
        }, ct);

        var provider = CreateProvider(port, TimeSpan.FromSeconds(10));
        var act = () => Send(provider, ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"Failed to send email via SMTP relay 127.0.0.1:{port}*Relay access denied*");

        // The provider disposes the connection on failure, which ends the scripted session.
        await server.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void The_message_carries_sender_recipient_reply_to_and_html_body()
    {
        using var message = SmtpEmailProvider.BuildMessage("BinStash", "binstash@example.test", "someone@example.test", "Hello", "<p>hi</p>", "support@example.test");

        message.From.Mailboxes.Should().ContainSingle(m => m.Address == "binstash@example.test" && m.Name == "BinStash");
        message.To.Mailboxes.Should().ContainSingle(m => m.Address == "someone@example.test");
        message.ReplyTo.Mailboxes.Should().ContainSingle(m => m.Address == "support@example.test");
        message.Subject.Should().Be("Hello");
        message.HtmlBody.Should().Be("<p>hi</p>");
    }

    [Fact]
    public void A_blank_reply_to_is_omitted()
    {
        using var message = SmtpEmailProvider.BuildMessage("BinStash", "binstash@example.test", "someone@example.test", "Hello", "<p>hi</p>", "");

        message.ReplyTo.Count.Should().Be(0);
    }
}
