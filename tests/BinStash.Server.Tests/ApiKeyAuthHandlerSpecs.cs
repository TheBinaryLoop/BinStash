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
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using BinStash.Core.Auditing;
using BinStash.Core.Auth;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth.ApiKeys;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Tests;

/// <summary>
/// Unit tests for <see cref="ApiKeyAuthHandler"/>.
/// These tests exercise key extraction, hash verification, expiry/revocation checks,
/// and claims construction without a running server or real database.
/// </summary>
public class ApiKeyAuthHandlerSpecs : IDisposable
{
    private const string SchemeName = "ApiKey";

    private readonly BinStashDbContext _db;
    private readonly PasswordHasher<ApiKey> _hasher;
    private readonly RecordingAuditLogWriter _audit = new();

    public ApiKeyAuthHandlerSpecs()
    {
        var options = new DbContextOptionsBuilder<BinStashDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new BinStashDbContext(options);
        _hasher = new PasswordHasher<ApiKey>();
    }

    public void Dispose() => _db.Dispose();

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>The state of the account a seeded key belongs to.</summary>
    public enum Subject
    {
        Active,
        Disabled,
        Expired,
        Missing
    }

    /// <summary>
    /// Creates an <see cref="ApiKey"/> in the in-memory database, returning
    /// both the persisted entity and the raw (unhashed) secret string. The key's subject (a
    /// service account or a user) is created too, in the given state.
    /// </summary>
    private async Task<(ApiKey key, string rawSecret)> SeedApiKeyAsync(bool isActive = true, DateTimeOffset? expiresAt = null, DateTimeOffset? revokedAt = null, SubjectType subjectType = SubjectType.ServiceAccount, string[]? scopes = null, Subject subject = Subject.Active)
    {
        var keyId = Guid.NewGuid();
        var rawSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var subjectId = Guid.NewGuid();

        if (subject != Subject.Missing && subjectType == SubjectType.ServiceAccount)
        {
            _db.ServiceAccounts.Add(new ServiceAccount
            {
                Id = subjectId,
                Name = "ci-" + subjectId.ToString("N"),
                TenantId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
                Disabled = subject == Subject.Disabled,
                ExpiresAt = subject == Subject.Expired ? DateTimeOffset.UtcNow.AddMinutes(-1) : null
            });
        }
        else if (subject != Subject.Missing && subjectType == SubjectType.User)
        {
            _db.Users.Add(new BinStashUser
            {
                Id = subjectId,
                UserName = subjectId + "@example.test",
                Email = subjectId + "@example.test",
                FirstName = "Key",
                LastName = "Holder",
                Status = subject == Subject.Active ? UserStatus.Active : UserStatus.Disabled
            });
        }

        var key = new ApiKey
        {
            Id = keyId,
            SubjectType = subjectType,
            SubjectId = subjectId,
            DisplayName = "test-key",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt,
            Scopes = scopes ?? [],
        };
        key.SecretHash = _hasher.HashPassword(key, rawSecret);

        _db.ApiKeys.Add(key);
        await _db.SaveChangesAsync();

        return (key, rawSecret);
    }

    /// <summary>
    /// Builds a handler and initializes it against a <see cref="DefaultHttpContext"/>
    /// that carries the given Authorization header value.
    /// </summary>
    private async Task<(ApiKeyAuthHandler handler, DefaultHttpContext ctx)> BuildHandlerAsync(
        string? authorizationHeaderValue)
    {
        var loggerFactory = LoggerFactory.Create(_ => { });

        var optionsMonitor = new FakeOptionsMonitor<AuthenticationSchemeOptions>(
            new AuthenticationSchemeOptions());

        var handler = new ApiKeyAuthHandler(optionsMonitor, loggerFactory, UrlEncoder.Default, _db, _hasher, _audit);

        var scheme = new AuthenticationScheme(SchemeName, null, typeof(ApiKeyAuthHandler));

        var ctx = new DefaultHttpContext
        {
            RequestServices = BuildServiceProvider()
        };
        if (authorizationHeaderValue is not null)
            ctx.Request.Headers["Authorization"] = authorizationHeaderValue;

        await handler.InitializeAsync(scheme, ctx);
        return (handler, ctx);
    }

    private static IServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication();
        return services.BuildServiceProvider();
    }

    // -----------------------------------------------------------------------
    // No Authorization header → NoResult (pass-through to next scheme)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task NoAuthorizationHeader_ReturnsNoResult()
    {
        var (handler, _) = await BuildHandlerAsync(null);

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue("missing header should be a pass-through, not a failure");
    }

    // -----------------------------------------------------------------------
    // Wrong scheme prefix → NoResult
    // -----------------------------------------------------------------------

    [Fact]
    public async Task WrongSchemePrefix_ReturnsNoResult()
    {
        var (handler, _) = await BuildHandlerAsync("Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.abc");

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue("Bearer prefix should not be claimed by ApiKey scheme");
    }

    // -----------------------------------------------------------------------
    // Malformed key (not <id>.<secret>) → Fail
    // -----------------------------------------------------------------------

    [Fact]
    public async Task MalformedKeyFormat_ReturnsFail()
    {
        var (handler, _) = await BuildHandlerAsync("ApiKey not-a-valid-key");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().NotBeNull();
    }

    // -----------------------------------------------------------------------
    // Unknown key ID → Fail
    // -----------------------------------------------------------------------

    [Fact]
    public async Task UnknownKeyId_ReturnsFail()
    {
        var unknownId = Guid.NewGuid();
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(unknownId)}.somesecret");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Contain("revoked/expired");
    }

    // -----------------------------------------------------------------------
    // Wrong secret → Fail
    // -----------------------------------------------------------------------

    [Fact]
    public async Task WrongSecret_ReturnsFail()
    {
        var (key, _) = await SeedApiKeyAsync();
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.wrongsecret");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be("Invalid API key.");
    }

    // -----------------------------------------------------------------------
    // Expired key → Fail
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ExpiredKey_ReturnsFail()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(expiresAt: DateTimeOffset.UtcNow.AddHours(-1));
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Contain("revoked/expired");
    }

    // -----------------------------------------------------------------------
    // Revoked key → Fail
    // -----------------------------------------------------------------------

    [Fact]
    public async Task RevokedKey_ReturnsFail()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(revokedAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Contain("revoked/expired");
    }

    // -----------------------------------------------------------------------
    // Valid key → Success, correct claims
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ValidKey_ReturnsSuccess_WithExpectedClaims()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(
            subjectType: SubjectType.ServiceAccount,
            scopes: ["repo:read", "repo:write"]);

        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();

        var principal = result.Principal!;
        principal.FindFirstValue(ClaimTypes.NameIdentifier)
            .Should().Be(key.SubjectId.ToString());
        principal.FindFirstValue("auth_type")
            .Should().Be("machine");
        principal.FindFirstValue("subject_type")
            .Should().Be(nameof(SubjectType.ServiceAccount));

        principal.Claims
            .Where(c => c.Type == "scope")
            .Select(c => c.Value)
            .Should().BeEquivalentTo(["repo:read", "repo:write"]);
    }

    // -----------------------------------------------------------------------
    // Valid key → LastUsedAt is updated
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ValidKey_UpdatesLastUsedAt()
    {
        var (key, rawSecret) = await SeedApiKeyAsync();
        key.LastUsedAt.Should().BeNull("no prior use");

        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");
        var before = DateTimeOffset.UtcNow;

        await handler.AuthenticateAsync();

        var updated = await _db.ApiKeys.SingleAsync(k => k.Id == key.Id, TestContext.Current.CancellationToken);
        updated.LastUsedAt.Should().NotBeNull();
        updated.LastUsedAt!.Value.Should().BeOnOrAfter(before);
    }

    // -----------------------------------------------------------------------
    // Scheme prefix is case-insensitive
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SchemePrefixIsCaseInsensitive_ReturnsSuccess()
    {
        var (key, rawSecret) = await SeedApiKeyAsync();

        var (handler, _) = await BuildHandlerAsync($"APIKEY {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue("scheme prefix matching must be case-insensitive");
    }

    // -----------------------------------------------------------------------
    // Audit: refusals involving a real key are recorded, noise is not
    // -----------------------------------------------------------------------

    [Fact]
    public async Task WrongSecret_IsAudited()
    {
        var (key, _) = await SeedApiKeyAsync();
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.wrongsecret");

        await handler.AuthenticateAsync();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.AuthApiKeyRejected);
        entry.Outcome.Should().Be(AuditOutcome.Denied);
        entry.TargetId.Should().Be(key.Id.ToString());
        entry.TargetName.Should().Be(key.DisplayName);
        entry.Metadata!["reason"].Should().Be("secret_mismatch");
    }

    [Fact]
    public async Task RevokedKey_IsAudited()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(revokedAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        await handler.AuthenticateAsync();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.AuthApiKeyRejected);
        entry.Metadata!["reason"].Should().Be("revoked_or_expired");
    }

    [Fact]
    public async Task UnknownKeyId_IsNotAudited()
    {
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(Guid.NewGuid())}.somesecret");

        await handler.AuthenticateAsync();

        _audit.Entries.Should().BeEmpty(
            "an unknown id touches no real credential, and auditing it would let anyone fill the table");
    }

    [Fact]
    public async Task MalformedKey_IsNotAudited()
    {
        var (handler, _) = await BuildHandlerAsync("ApiKey not-a-valid-key");

        await handler.AuthenticateAsync();

        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidKey_IsNotAudited()
    {
        var (key, rawSecret) = await SeedApiKeyAsync();
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        await handler.AuthenticateAsync();

        _audit.Entries.Should().BeEmpty("successful machine auth happens on every CI request; the trail records what it did, not that it authenticated");
    }

    // -----------------------------------------------------------------------
    // The key's subject must still be allowed to act
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData(SubjectType.ServiceAccount, Subject.Disabled, "subject_disabled")]
    [InlineData(SubjectType.ServiceAccount, Subject.Expired, "subject_expired")]
    [InlineData(SubjectType.ServiceAccount, Subject.Missing, "subject_missing")]
    [InlineData(SubjectType.User, Subject.Disabled, "subject_disabled")]
    [InlineData(SubjectType.User, Subject.Missing, "subject_missing")]
    [InlineData(SubjectType.Group, Subject.Active, "unsupported_subject")]
    public async Task KeyOfASubjectThatMayNotAct_IsRefused_Audited_AndNotMarkedUsed(SubjectType subjectType, Subject subject, string reason)
    {
        var (key, rawSecret) = await SeedApiKeyAsync(subjectType: subjectType, subject: subject);
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be("API key revoked/expired.");

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be(AuditActions.AuthApiKeyRejected);
        entry.Outcome.Should().Be(AuditOutcome.Denied);
        entry.TargetId.Should().Be(key.Id.ToString());
        entry.Metadata!["reason"].Should().Be(reason);

        _db.ChangeTracker.Clear();
        (await _db.ApiKeys.SingleAsync(k => k.Id == key.Id, TestContext.Current.CancellationToken)).LastUsedAt.Should().BeNull();
    }

    [Fact]
    public async Task KeyOfADisabledServiceAccount_WithAWrongSecret_IsRefusedForTheSecret()
    {
        // Only the key's holder learns that the account is disabled.
        var (key, _) = await SeedApiKeyAsync(subject: Subject.Disabled);
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.wrongsecret");

        var result = await handler.AuthenticateAsync();

        result.Failure!.Message.Should().Be("Invalid API key.");
        _audit.Entries.Should().ContainSingle().Which.Metadata!["reason"].Should().Be("secret_mismatch");
    }

    [Fact]
    public async Task KeyOfAnActiveUser_IsAccepted()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(subjectType: SubjectType.User);
        var (handler, _) = await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        result.Principal!.FindFirstValue("subject_type").Should().Be(nameof(SubjectType.User));
    }

    [Fact]
    public async Task ReEnablingTheServiceAccount_RestoresItsKeys()
    {
        var (key, rawSecret) = await SeedApiKeyAsync(subject: Subject.Disabled);
        (await (await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}")).handler.AuthenticateAsync()).Succeeded.Should().BeFalse();

        var account = await _db.ServiceAccounts.SingleAsync(s => s.Id == key.SubjectId, TestContext.Current.CancellationToken);
        account.Disabled = false;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await (await BuildHandlerAsync($"ApiKey {EncodeId(key.Id)}.{rawSecret}")).handler.AuthenticateAsync()).Succeeded.Should().BeTrue();
    }

    private sealed class RecordingAuditLogWriter : IAuditLogWriter
    {
        public List<AuditEntryDraft> Entries { get; } = [];

        public Task WriteAsync(AuditEntryDraft entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Encodes a key id the same way <c>ServiceAccountEndpoints</c> mints it — hex of
    /// <see cref="Guid.ToByteArray"/> — so the tests exercise the real on-the-wire key format.
    /// </summary>
    private static string EncodeId(Guid id) => Convert.ToHexStringLower(id.ToByteArray());

    // -----------------------------------------------------------------------
    // Helper: minimal IOptionsMonitor implementation
    // -----------------------------------------------------------------------

    private sealed class FakeOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable OnChange(Action<T, string?> listener) => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
