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

using System.Net;
using System.Net.Http.Headers;
using BinStash.Core.Auth.Tokens;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using BinStash.Server.Configuration;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;

namespace BinStash.Server.Tests.Auth;

/// <summary>
/// The JWT issuer is optional. Unset, a Production server used to issue tokens without an
/// <c>iss</c> claim and then reject every one of them (issuer validation on, no valid issuer):
/// login worked, every bearer request was a 401, and nothing was logged. Now an unset issuer means
/// <see cref="JwtSettings.DefaultIssuer"/> on both sides.
/// </summary>
[Collection(BinStash.Server.Tests.Billing.BillingStartupTests.RealServerHostCollection)]
public sealed class JwtIssuerSpecs
{
    private const string Key = "a-production-signing-key-that-is-long-enough-for-hs256";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unset_or_blank_issuer_means_the_default(string? configured)
    {
        new JwtSettings { Key = Key, Issuer = configured! }.Issuer.Should().Be(JwtSettings.DefaultIssuer);
    }

    [Fact]
    public void Configured_issuer_is_kept()
    {
        new JwtSettings { Key = Key, Issuer = "https://binstash.example" }.Issuer.Should().Be("https://binstash.example");
    }

    /// <summary>
    /// The real server, as an operator would run it after the install docs: Production, a signing
    /// key, no issuer. A token issued by the server's own token service is accepted by its own
    /// bearer authentication.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("https://binstash.example")]
    public async Task Production_server_accepts_its_own_bearer_tokens(string? issuer)
    {
        var dbName = Guid.NewGuid().ToString();
        await using var factory = new WebApplicationFactory<BinStashServerEntryPoint>()
            .WithWebHostBuilder(host =>
            {
                host.UseEnvironment("Production");
                host.ConfigureLogging(logging => logging.ClearProviders());
                host.UseSetting("Auth:Jwt:Key", Key);
                if (issuer is not null)
                    host.UseSetting("Auth:Jwt:Issuer", issuer);
                host.UseSetting("Storage:AllowedRootPath", Path.Combine(Path.GetTempPath(), "binstash-jwt-issuer-specs"));
                host.ConfigureServices(services =>
                {
                    var toRemove = services
                        .Where(d => d.ServiceType == typeof(DbContextOptions<BinStashDbContext>)
                                    || (d.ServiceType.IsGenericType
                                        && d.ServiceType.GetGenericTypeDefinition() == typeof(IDbContextOptionsConfiguration<>)
                                        && d.ServiceType.GenericTypeArguments[0] == typeof(BinStashDbContext)))
                        .ToList();
                    foreach (var d in toRemove) services.Remove(d);
                    services.AddDbContext<BinStashDbContext>(options => options.UseInMemoryDatabase(dbName));
                });
            });

        using var client = factory.CreateClient();

        string accessToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // An initialized instance: before setup the API answers 503 whatever the credentials.
            var db = scope.ServiceProvider.GetRequiredService<BinStashDbContext>();
            var setup = await db.SetupStates.SingleOrDefaultAsync(s => s.Id == 1, Ct);
            if (setup is null)
                db.SetupStates.Add(new SetupState { Id = 1, IsInitialized = true });
            else
                setup.IsInitialized = true;
            await db.SaveChangesAsync(Ct);

            var users = scope.ServiceProvider.GetRequiredService<UserManager<BinStashUser>>();
            var user = new BinStashUser
            {
                Id = Guid.CreateVersion7(),
                UserName = "jwt@example.test",
                Email = "jwt@example.test",
                EmailConfirmed = true,
                FirstName = "Jwt",
                LastName = "User"
            };
            (await users.CreateAsync(user, "Local#Passw0rd!")).Succeeded.Should().BeTrue();
            (accessToken, _) = await scope.ServiceProvider.GetRequiredService<ITokenService>().CreateTokensAsync(user);
        }

        new JsonWebToken(accessToken).Issuer.Should().Be(issuer ?? JwtSettings.DefaultIssuer, "every token names an issuer");

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/manage/info");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }
}
