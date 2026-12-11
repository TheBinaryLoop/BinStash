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

using System.Security.Cryptography;
using System.Text;
using BinStash.Server.Auth.Sso;
using BinStash.Server.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace BinStash.Server.Tests.Sso;

/// <summary>
/// The CLI's one-time code is what crosses the browser. It must be worthless without the PKCE
/// verifier, usable once, and only ever delivered to a loopback address.
/// </summary>
public sealed class SsoCliCodeServiceSpecs
{
    private readonly SsoCliCodeService _sut = new(new EphemeralDataProtectionProvider(), new MemoryCache(new MemoryCacheOptions()));

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    [Fact]
    public void Code_RedeemsWithMatchingVerifier()
    {
        var (verifier, challenge) = Pkce();
        var userId = Guid.NewGuid();

        var code = _sut.Issue(userId, challenge);

        _sut.Redeem(code, verifier).Should().Be(userId);
    }

    [Fact]
    public void Code_IsSingleUse()
    {
        var (verifier, challenge) = Pkce();
        var code = _sut.Issue(Guid.NewGuid(), challenge);

        _sut.Redeem(code, verifier).Should().NotBeNull();
        _sut.Redeem(code, verifier).Should().BeNull();
    }

    [Fact]
    public void Code_WithWrongVerifier_IsRefused_AndNotBurned()
    {
        var (verifier, challenge) = Pkce();
        var (otherVerifier, _) = Pkce();
        var code = _sut.Issue(Guid.NewGuid(), challenge);

        _sut.Redeem(code, otherVerifier).Should().BeNull();
        // A failed guess must not let an attacker burn the legitimate CLI's code.
        _sut.Redeem(code, verifier).Should().NotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-code")]
    [InlineData(null)]
    public void MalformedCode_IsRefused(string? code)
    {
        var (verifier, _) = Pkce();
        _sut.Redeem(code, verifier).Should().BeNull();
    }

    [Fact]
    public void Code_FromAnotherKeyRing_IsRefused()
    {
        var (verifier, challenge) = Pkce();
        var foreign = new SsoCliCodeService(new EphemeralDataProtectionProvider(), new MemoryCache(new MemoryCacheOptions()));
        var code = foreign.Issue(Guid.NewGuid(), challenge);

        _sut.Redeem(code, verifier).Should().BeNull();
    }

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    [InlineData(0, false)]
    public void Ports_OutsideTheUnprivilegedRange_AreRejected(int port, bool valid)
    {
        SsoCliCodeService.IsValidPort(port).Should().Be(valid);
    }

    [Fact]
    public void LoopbackRedirect_AlwaysTargetsLocalhost()
    {
        var url = new Uri(SsoCliCodeService.LoopbackRedirect(51234, "a/b+c", "state123"));

        url.Host.Should().Be("127.0.0.1");
        url.Port.Should().Be(51234);
        url.AbsolutePath.Should().Be("/callback");
    }

    [Theory]
    [InlineData("plain-challenge", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOP=", false)]
    public void Challenge_MustBeAnS256Digest(string challenge, bool valid)
    {
        SsoCliCodeService.IsValidChallenge(challenge).Should().Be(valid);
    }

    [Theory]
    [InlineData("/workspaces", true)]
    [InlineData("/t/abc/repositories?x=1", true)]
    [InlineData("/", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("/redirect?to=https://evil.example", false)]
    [InlineData("evil", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ReturnUrl_MustBeALocalPath(string? url, bool expected)
    {
        SsoEndpoints.IsLocalUrl(url).Should().Be(expected);
    }
}
