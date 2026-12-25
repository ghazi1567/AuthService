using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Audit;
using AuthService.Api.Features.Login;
using AuthService.Api.Features.TokenExchange;
using AuthService.IntegrationTests.Infrastructure;
using AuthService.IntegrationTests.Proxy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec02;

/// <summary>
/// SEC-02 (AUTH-289): one IPv6 customer normally has a whole /64, so the per-address limits count the /64 and not the single address.
/// The tests have no workbook Test Case ID: the ticket's acceptance criteria cover them. In-process requests have no address, so a
/// test says which peer a request comes from with the <c>X-Test-Peer</c> header.
/// </summary>
public sealed class Ipv6RateLimitTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    protected override HarnessOptions Options => new()
    {
        Settings = new()
        {
            ["Auth:LoginProtection:IpLimit"] = "2",
            ["Auth:TokenExchange:UserLimit"] = "2",
        },
        ConfigureServices = services => services.AddTransient<IStartupFilter, PeerStartupFilter>(),
    };

    [Fact]
    public async Task SEC02_AddressesInOneIpv6Slash64ShareACounter()
    {
        var ct = TestContext.Current.CancellationToken;

        (await LoginAsync("2001:db8:1:2::1", ct)).ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync("2001:db8:1:2:aaaa:bbbb:cccc:dddd", ct)).ShouldBe(HttpStatusCode.Unauthorized);

        (await LoginAsync("2001:db8:1:2:ffff:ffff:ffff:ffff", ct)).ShouldBe(HttpStatusCode.TooManyRequests, "a new address in the same /64 is the same customer");
    }

    [Fact]
    public async Task SEC02_DifferentIpv6Slash64sHaveTheirOwnCounters()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await LoginAsync("2001:db8:1:2::1", ct);
        }

        (await LoginAsync("2001:db8:1:2::1", ct)).ShouldBe(HttpStatusCode.TooManyRequests);

        // The neighbouring /64: only the last bit of the prefix differs.
        (await LoginAsync("2001:db8:1:3::1", ct)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SEC02_AnIpv4MappedAddressSharesTheCounterOfTheIpv4Address()
    {
        var ct = TestContext.Current.CancellationToken;

        (await LoginAsync("::ffff:203.0.113.9", ct)).ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync("203.0.113.9", ct)).ShouldBe(HttpStatusCode.Unauthorized);

        (await LoginAsync("::ffff:203.0.113.9", ct)).ShouldBe(HttpStatusCode.TooManyRequests);
        (await LoginAsync("203.0.113.9", ct)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task SEC02_Ipv4AddressesAreStillCountedOneByOneEvenWhenMapped()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await LoginAsync("::ffff:203.0.113.9", ct);
        }

        // Every mapped address is inside ::/64, so mapping has to come before the prefix or all of IPv4 would share one counter.
        (await LoginAsync("::ffff:203.0.113.10", ct)).ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync("203.0.113.11", ct)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SEC02_TokenExchangeWithNoValidTokenIsAlsoCountedByTheSlash64()
    {
        var ct = TestContext.Current.CancellationToken;

        (await ExchangeAsync("2001:db8:1:2::1", ct)).ShouldBe(HttpStatusCode.Unauthorized);
        (await ExchangeAsync("2001:db8:1:2::2", ct)).ShouldBe(HttpStatusCode.Unauthorized);

        (await ExchangeAsync("2001:db8:1:2::3", ct)).ShouldBe(HttpStatusCode.TooManyRequests);
        (await ExchangeAsync("2001:db8:1:3::1", ct)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd")]
    [InlineData("::ffff:203.0.113.9")]
    public async Task SEC02_AuditEntriesKeepTheRealAddress(string peer)
    {
        var ct = TestContext.Current.CancellationToken;

        await LoginAsync(peer, ct);

        var addresses = new List<string?>();
        await WithDbAsync(async db => addresses = await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.Action == AuditActions.LoginFailed)
            .Select(entry => entry.SourceIp)
            .ToListAsync(ct));
        addresses.ShouldBe([peer]);
    }

    private Task<HttpStatusCode> LoginAsync(string peer, CancellationToken ct) =>
        SendAsync(LoginEndpoints.Route, new { email = Email, password = "not the password" }, peer, ct);

    private Task<HttpStatusCode> ExchangeAsync(string peer, CancellationToken ct) =>
        SendAsync(TokenExchangeEndpoints.Route, new { tenantId = Guid.NewGuid(), applicationId = Guid.NewGuid() }, peer, ct);

    private async Task<HttpStatusCode> SendAsync(string route, object body, string peer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body) };
        request.Headers.Add(PeerStartupFilter.Header, peer);
        using var response = await Client.SendAsync(request, ct);
        return response.StatusCode;
    }
}
