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

namespace BinStash.Server.Configuration;

public sealed class EmailSettings
{
    public string Provider { get; set; } = "None";
    public SharedEmailSettings? Shared { get; set; }
    public BrevoSettings? Brevo { get; set; }
    public SmtpSettings? Smtp { get; set; }
}

public sealed class SharedEmailSettings
{
    public string? FromEmail { get; set; }
    public string? SupportEmail { get; set; }
}

public sealed class BrevoSettings
{
    public string ApiKey { get; set; } = "";
}

/// <summary>
/// SMTP relay settings, bound from <c>Email:Smtp:*</c>. The keys are the ones the instance-settings
/// mutation writes; see <see cref="BinStash.Server.Email.Providers.SmtpConnectionOptions"/> for how
/// they are validated and defaulted.
/// </summary>
public sealed class SmtpSettings
{
    public string? Host { get; set; }

    /// <summary>Port to connect to. When unset, the conventional port for <see cref="Security"/> is used.</summary>
    public int? Port { get; set; }

    /// <summary>Login name. Leave empty for an anonymous relay; no authentication is attempted then.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>One of <c>None</c>, <c>StartTls</c> or <c>SslOnConnect</c>. Defaults to <c>StartTls</c> when unset.</summary>
    public string? Security { get; set; }

    /// <summary>
    /// Whether the relay's TLS certificate is checked for revocation. On by default; an air-gapped
    /// network whose internal CA publishes no reachable CRL/OCSP endpoint may need to turn it off.
    /// Configuration-only (appsettings / environment), deliberately not exposed in the UI.
    /// </summary>
    public bool CheckCertificateRevocation { get; set; } = true;

    /// <summary>Upper bound for one complete send (connect, authenticate, transmit, disconnect).</summary>
    public int TimeoutSeconds { get; set; } = 30;
}