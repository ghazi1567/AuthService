using System.Net;
using System.Net.Http.Json;
using AuthService.Api.RateLimiting;
using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec27;

/// <summary>
/// SEC-27 (AUTH-315): a window or cleanup interval that is far too large overflows the in-memory or timer arithmetic, so a limit stops
/// applying or the cleanup loops without pause. Either stops the deployment instead.
/// </summary>
public sealed class RateLimitMaximumTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    [Theory]
    [InlineData("Auth:LoginProtection:IpWindowMinutes", "1441", 1440)]
    [InlineData("Auth:PasswordReset:IpWindowMinutes", "1441", 1440)]
    [InlineData("Auth:Applications:TokenIpWindowMinutes", "1441", 1440)]
    [InlineData("Auth:TokenExchange:UserWindowMinutes", "1441", 1440)]
    [InlineData("Auth:EmailVerification:ResendIpWindowMinutes", "1441", 1440)]
    [InlineData("Auth:LoginProtection:IpWindowMinutes", "2147483647", 1440)]
    [InlineData("Auth:RateLimit:CleanupSeconds", "86401", 86400)]
    [InlineData("Auth:RateLimit:CleanupSeconds", "2147483647", 86400)]
    public async Task SEC27_AWindowOrIntervalAboveItsMaximumStopsTheServiceAndNamesTheSetting(string key, string value, int maximum)
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { [key] = value } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain($"{key} is {value}, which must be at most {maximum}.");
    }

    [Theory]
    [InlineData(RateLimitOptions.Postgres)]
    [InlineData(RateLimitOptions.Memory)]
    public async Task SEC27_TheLargestAllowedValuesStartAndStillLimit(string store)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await AuthApiHarness.CreateAsync(Postgres, ct, new HarnessOptions
        {
            Settings = new()
            {
                ["Auth:RateLimit:Store"] = store,
                ["Auth:RateLimit:CleanupSeconds"] = "86400",
                ["Auth:LoginProtection:IpLimit"] = "1",
                ["Auth:LoginProtection:IpWindowMinutes"] = "1440",
                ["Auth:PasswordReset:IpWindowMinutes"] = "1440",
                ["Auth:Applications:TokenIpWindowMinutes"] = "1440",
                ["Auth:TokenExchange:UserWindowMinutes"] = "1440",
                ["Auth:EmailVerification:ResendIpWindowMinutes"] = "1440",
            },
        });
        var body = new { email = "nobody@example.test", password = "not the password" };

        (await harness.Client.PostAsJsonAsync("/api/auth/login", body, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await harness.Client.PostAsJsonAsync("/api/auth/login", body, ct)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }
}
