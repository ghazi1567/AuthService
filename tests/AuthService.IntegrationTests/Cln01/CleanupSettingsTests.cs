using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Cln01;

/// <summary>
/// SEC-61 (AUTH-380): a negative refresh-token retention removes tokens that have not expired, and 0 removes them the moment they
/// expire, so a value below 1 stops the deployment.
/// </summary>
public sealed class CleanupSettingsTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Key = "Auth:Cleanup:RefreshTokenDays";

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-2147483648")]
    public async Task SEC61_ARefreshTokenRetentionBelowOneDayStopsTheServiceAndNamesTheSetting(string value)
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { [Key] = value } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain($"{Key} is {value}, which must be at least 1.");
    }

    [Fact]
    public async Task SEC61_TheDefaultRetentionAndOneDayStart()
    {
        await using var defaults = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken);
        (await defaults.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        await using var one = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken, new HarnessOptions
        {
            Settings = new() { [Key] = "1" },
        });
        (await one.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}
