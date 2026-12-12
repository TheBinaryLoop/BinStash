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

using MailKit.Net.Smtp;
using MimeKit;

namespace BinStash.Server.Email.Providers;

/// <summary>
/// Sends mail through an SMTP server or relay — the provider for on-premises and air-gapped
/// installs that cannot reach a hosted email API.
/// </summary>
/// <remarks>
/// One connection per message. Instances are transient and configured per send from the current
/// settings, so a change saved in the instance-settings UI applies to the very next email without
/// a restart, and no connection is kept open to a relay whose settings may since have changed.
/// </remarks>
public sealed class SmtpEmailProvider : IEmailProvider
{
    private readonly ILogger<SmtpEmailProvider> _logger;

    private SmtpConnectionOptions? _options;

    public SmtpEmailProvider(ILogger<SmtpEmailProvider> logger)
    {
        _logger = logger;
    }

    public void Setup(SmtpConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public async Task SendEmailAsync(string senderName, string senderEmail, string recipientEmail, string subject, string htmlContent, string replyToEmail, CancellationToken cancellationToken = default)
    {
        var options = _options ?? throw new InvalidOperationException("SmtpEmailProvider is not set up. Call Setup() with valid SMTP options before sending emails.");

        // The client's own Timeout bounds each individual read/write; this bounds the whole
        // exchange. Registration and password-reset requests await the send inline, so a relay
        // that accepts the connection and then stalls must not hold the request open for minutes.
        using var timeout = new CancellationTokenSource(options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        using var client = new SmtpClient();
        client.Timeout = (int)options.Timeout.TotalMilliseconds;
        client.CheckCertificateRevocation = options.CheckCertificateRevocation;

        try
        {
            using var message = BuildMessage(senderName, senderEmail, recipientEmail, subject, htmlContent, replyToEmail);

            await client.ConnectAsync(options.Host, options.Port, options.Security, linked.Token);

            if (options.RequiresAuthentication && options.Username is { } username)
                await client.AuthenticateAsync(username, options.Password ?? string.Empty, linked.Token);

            // SmtpSendRequest's default is to throw when the relay refuses a recipient ("relay
            // access denied" is the typical misconfiguration on an internal relay). The check
            // below keeps that a failure even if a send ever returns with the recipient listed
            // as rejected instead, so the test email can never report success for a dropped mail.
            var result = await client.SendAsync(new SmtpSendRequest(message), linked.Token);
            await client.DisconnectAsync(true, linked.Token);

            if (result.RejectedRecipients.Count > 0)
                throw new InvalidOperationException($"The relay did not accept the recipient. Server response: {result.ResponseText}");

            // The recipient is not logged: delivery detail belongs to the relay's own logs, and
            // these logs are shipped and retained on different terms from the database.
            _logger.LogInformation("Email sent via SMTP relay {Host}:{Port}. Server response: {Response}",
                options.Host, options.Port, result.ResponseText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && timeout.IsCancellationRequested))
        {
            // Either the overall deadline fired, or the client's per-operation Timeout (MailKit's
            // own TimeoutException) got there first — the same failure as far as an admin cares.
            _logger.LogError(ex, "Sending email via SMTP relay {Host}:{Port} ({Security}) timed out after {TimeoutSeconds}s.",
                options.Host, options.Port, options.Security, options.Timeout.TotalSeconds);
            throw new TimeoutException(
                $"Sending email via SMTP relay {options.Host}:{options.Port} timed out after {options.Timeout.TotalSeconds:0} seconds.", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email via SMTP relay {Host}:{Port} ({Security}, authenticated: {Authenticated}).",
                options.Host, options.Port, options.Security, options.RequiresAuthentication);
            throw new InvalidOperationException(
                $"Failed to send email via SMTP relay {options.Host}:{options.Port} ({options.Security}): {ex.Message}", ex);
        }
    }

    internal static MimeMessage BuildMessage(string senderName, string senderEmail, string recipientEmail, string subject, string htmlContent, string? replyToEmail)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(senderName, senderEmail));
        message.To.Add(MailboxAddress.Parse(recipientEmail));
        if (!string.IsNullOrWhiteSpace(replyToEmail))
            message.ReplyTo.Add(MailboxAddress.Parse(replyToEmail));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlContent }.ToMessageBody();
        return message;
    }
}
