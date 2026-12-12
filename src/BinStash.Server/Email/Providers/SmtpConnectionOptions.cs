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
using MailKit.Security;

namespace BinStash.Server.Email.Providers;

/// <summary>
/// The validated, fully-defaulted form of <see cref="SmtpSettings"/> that
/// <see cref="SmtpEmailProvider"/> connects with.
/// </summary>
/// <remarks>
/// Deliberately a class rather than a record: a record's generated <c>ToString</c> would print the
/// password into any log line or exception message that formats the options.
/// </remarks>
public sealed class SmtpConnectionOptions
{
    /// <summary>The security values the instance-settings UI offers, mapped to MailKit's options.</summary>
    /// <remarks>
    /// An explicit map rather than <c>Enum.Parse</c> on <see cref="SecureSocketOptions"/>: that would
    /// also accept <c>Auto</c>, <c>StartTlsWhenAvailable</c> and bare numbers, and the latter two can
    /// silently fall back to sending credentials in clear text.
    /// </remarks>
    private static readonly Dictionary<string, SecureSocketOptions> SecurityModes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["None"] = SecureSocketOptions.None,
        ["StartTls"] = SecureSocketOptions.StartTls,
        ["SslOnConnect"] = SecureSocketOptions.SslOnConnect,
    };

    public const string DefaultSecurity = "StartTls";

    /// <summary>The configuration values accepted for <see cref="SmtpSettings.Security"/>.</summary>
    public static IReadOnlyCollection<string> SupportedSecurityModes => SecurityModes.Keys;

    /// <summary>Whether <paramref name="value"/> is a supported security mode. Blank counts as supported: it means the default.</summary>
    public static bool IsSupportedSecurity(string? value)
        => string.IsNullOrWhiteSpace(value) || SecurityModes.ContainsKey(value.Trim());

    public required string Host { get; init; }
    public required int Port { get; init; }
    public required SecureSocketOptions Security { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public bool CheckCertificateRevocation { get; init; } = true;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Authentication is attempted only when a username is configured. A password left over from
    /// an earlier authenticated setup is ignored, so switching to an anonymous relay only needs
    /// the username cleared.
    /// </summary>
    public bool RequiresAuthentication => !string.IsNullOrWhiteSpace(Username);

    /// <summary>
    /// Validates <paramref name="settings"/> and fills in defaults.
    /// </summary>
    /// <exception cref="InvalidOperationException">The settings cannot be used to connect.</exception>
    public static SmtpConnectionOptions FromSettings(SmtpSettings? settings)
    {
        if (settings is null || string.IsNullOrWhiteSpace(settings.Host))
            throw new InvalidOperationException("SMTP host must be configured when using the SMTP email provider.");

        var security = ParseSecurity(settings.Security);

        if (settings.Port is { } port && port is < 1 or > 65535)
            throw new InvalidOperationException($"SMTP port must be between 1 and 65535, but is {port}.");

        if (settings.TimeoutSeconds <= 0)
            throw new InvalidOperationException($"SMTP timeout must be greater than zero seconds, but is {settings.TimeoutSeconds}.");

        return new SmtpConnectionOptions
        {
            Host = settings.Host.Trim(),
            Port = settings.Port ?? DefaultPort(security),
            Security = security,
            Username = string.IsNullOrWhiteSpace(settings.Username) ? null : settings.Username.Trim(),
            Password = settings.Password,
            CheckCertificateRevocation = settings.CheckCertificateRevocation,
            Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
        };
    }

    /// <summary>
    /// Maps a configured security value to MailKit's option. Unset means <see cref="DefaultSecurity"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is not one of the supported modes.</exception>
    public static SecureSocketOptions ParseSecurity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return SecurityModes[DefaultSecurity];

        if (SecurityModes.TryGetValue(value.Trim(), out var security))
            return security;

        throw new InvalidOperationException(
            $"Unsupported SMTP security mode '{value}'. Supported values: {string.Join(", ", SecurityModes.Keys)}.");
    }

    /// <summary>The conventional port for each security mode: 465 for implicit TLS, 587 for submission with STARTTLS, 25 otherwise.</summary>
    public static int DefaultPort(SecureSocketOptions security) => security switch
    {
        SecureSocketOptions.SslOnConnect => 465,
        SecureSocketOptions.StartTls => 587,
        _ => 25,
    };
}
