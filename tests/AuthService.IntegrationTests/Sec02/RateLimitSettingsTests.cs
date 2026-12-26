using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec02;

/// <summary>
/// SEC-02 (AUTH-289): a limit below 1 refuses everyone and a window below 1 minute limits nobody, so either stops the deployment.
/// </summary>
public sealed class RateLimitSettingsTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    [Theory]
    [InlineData("Auth:LoginProtection:IpLimit", "0")]
    [InlineData("Auth:LoginProtection:IpLimit", "-1")]
    [InlineData("Auth:LoginProtection:IpWindowMinutes", "0")]
    [InlineData("Auth:LoginProtection:IpWindowMinutes", "-1")]
    [InlineData("Auth:PasswordReset:IpLimit", "0")]
    [InlineData("Auth:PasswordReset:IpWindowMinutes", "0")]
    [InlineData("Auth:Applications:TokenIpLimit", "0")]
    [InlineData("Auth:Applications:TokenIpWindowMinutes", "0")]
    [InlineData("Auth:TokenExchange:UserLimit", "0")]
    [InlineData("Auth:TokenExchange:UserWindowMinutes", "0")]
    [InlineData("Auth:EmailVerification:ResendIpLimit", "0")]
    [InlineData("Auth:EmailVerification:ResendIpWindowMinutes", "0")]
    public async Task SEC02_ALimitOrWindowBelowOneStopsTheServiceAndNamesTheSetting(string key, string value)
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { [key] = value } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain($"{key} is {value}, which must be at least 1.");
    }

    [Fact]
    public async Task SEC02_ALimitAndWindowOfOneAreAllowed()
    {
        await using var harness = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken, new HarnessOptions
        {
            Settings = new() { ["Auth:LoginProtection:IpLimit"] = "1", ["Auth:LoginProtection:IpWindowMinutes"] = "1" },
        });

        (await harness.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}
