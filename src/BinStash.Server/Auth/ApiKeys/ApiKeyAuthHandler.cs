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

using System.Security.Claims;
using System.Text.Encodings.Web;
using BinStash.Core.Auditing;
using BinStash.Core.Auth;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Auth.ApiKeys;

public class ApiKeyAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, BinStashDbContext db, IPasswordHasher<ApiKey> hasher, IAuditLogWriter audit) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var auth) ||
            !auth.ToString().StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var value = auth.ToString()["ApiKey ".Length..].Trim();
        var parts = value.Split('.', 2);
        if (parts.Length != 2)
            return AuthenticateResult.Fail("Invalid API key format.");

        Guid keyId;
        try
        {
            // The key id is encoded as the hex of ApiKey.Id.ToByteArray() (see
            // ServiceAccountEndpoints.CreateApiKeyForServiceAccountAsync), so it must be decoded the
            // same way the refresh-token endpoint does (new Guid(byte[])). Guid.TryParse interprets
            // the 32-hex "N" form with a different byte order and would never match the stored id.
            keyId = new Guid(Convert.FromHexString(parts[0]));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return AuthenticateResult.Fail("Invalid API key format.");
        }

        var secret = parts[1];

        var key = await db.ApiKeys.SingleOrDefaultAsync(k => k.Id == keyId);

        if (key is null)
            return AuthenticateResult.Fail("API key revoked/expired.");

        // Only refusals involving a key that actually exists are recorded. A malformed or unknown
        // key id costs a parse and a miss, and auditing those would let anyone fill the table by
        // sending nonsense to any endpoint — the audit trail would become the amplifier. A real
        // key being refused is the event worth keeping: a revoked credential still in use, or a
        // secret that no longer matches.
        if (!key.IsActive)
        {
            await AuditRejectionAsync(key, "revoked_or_expired");
            return AuthenticateResult.Fail("API key revoked/expired.");
        }

        var verified = hasher.VerifyHashedPassword(key, key.SecretHash, secret);
        if (verified == PasswordVerificationResult.Failed)
        {
            await AuditRejectionAsync(key, "secret_mismatch");
            return AuthenticateResult.Fail("Invalid API key.");
        }

        // A key is only as good as the account it belongs to. Checked after the secret, so only the
        // key's holder learns why it is refused — and before LastUsedAt, so a refused key does not
        // look used.
        if (await GetSubjectRefusalAsync(key) is { } refusal)
        {
            await AuditRejectionAsync(key, refusal);
            return AuthenticateResult.Fail("API key revoked/expired.");
        }

        key.LastUsedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, key.SubjectId.ToString()),
            new("auth_type", "machine"),
            new("subject_type", key.SubjectType.ToString()),
        };
        claims.AddRange(key.Scopes.Select(scope => new Claim("scope", scope)));

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }

    /// <summary>
    /// Why the key's subject may not authenticate, or <c>null</c> when it may.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Service account: it must exist (keys are tied to it by id only, not by a foreign key),
    /// must not be disabled, and must not have expired.</item>
    /// <item>User: the account must exist and be active. Lockout is not checked, for the reason
    /// given on <c>AccountSessionValidator</c>.</item>
    /// <item>Anything else (a group) has no business holding a key and is refused.</item>
    /// </list>
    /// </remarks>
    private async Task<string?> GetSubjectRefusalAsync(ApiKey key)
    {
        var ct = Context.RequestAborted;
        switch (key.SubjectType)
        {
            case SubjectType.ServiceAccount:
            {
                var serviceAccount = await db.ServiceAccounts
                    .AsNoTracking()
                    .Where(s => s.Id == key.SubjectId)
                    .Select(s => new { s.Disabled, s.ExpiresAt })
                    .SingleOrDefaultAsync(ct);

                if (serviceAccount is null)
                    return "subject_missing";
                if (serviceAccount.Disabled)
                    return "subject_disabled";
                if (serviceAccount.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
                    return "subject_expired";
                return null;
            }

            case SubjectType.User:
            {
                var status = await db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == key.SubjectId)
                    .Select(u => (UserStatus?)u.Status)
                    .SingleOrDefaultAsync(ct);

                return status switch
                {
                    null => "subject_missing",
                    UserStatus.Active => null,
                    _ => "subject_disabled"
                };
            }

            default:
                return "unsupported_subject";
        }
    }

    private Task AuditRejectionAsync(ApiKey key, string reason)
        => audit.WriteAsync(new AuditEntryDraft
        {
            Action = AuditActions.AuthApiKeyRejected,
            InstanceScoped = true,
            Outcome = AuditOutcome.Denied,
            TargetType = nameof(ApiKey),
            TargetId = key.Id.ToString(),
            TargetName = key.DisplayName,
            Metadata = new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["subjectType"] = key.SubjectType.ToString(),
                ["subjectId"] = key.SubjectId
            }
        }, Context.RequestAborted);
}
