using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec17;

/// <summary>
/// SEC-17 (AUTH-304): a lockout after less than 1 attempt locks on the first wrong password and a lockout of less than 1 minute
/// protects nothing, so either stops the deployment.
/// </summary>
public sealed class LoginLockoutSettingsTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    [Theory]
    [InlineData("Auth:LoginProtection:MaxFailedAttempts", "0")]
    [InlineData("Auth:LoginProtection:MaxFailedAttempts", "-1")]
    [InlineData("Auth:LoginProtection:LockoutMinutes", "0")]
    [InlineData("Auth:LoginProtection:LockoutMinutes", "-1")]
    public async Task SEC17_ALockoutSettingBelowOneStopsTheServiceAndNamesTheSetting(string key, string value)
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

    [Theory]
    [InlineData("Auth:LoginProtection:MaxFailedAttempts", "101", 100)]
    [InlineData("Auth:LoginProtection:MaxFailedAttempts", "2147483647", 100)]
    [InlineData("Auth:LoginProtection:LockoutMinutes", "1441", 1440)]
    [InlineData("Auth:LoginProtection:LockoutMinutes", "2147483647", 1440)]
    public async Task SEC30_ALockoutSettingAboveItsMaximumStopsTheServiceAndNamesTheSetting(string key, string value, int maximum)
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

    [Fact]
    public async Task SEC30_TheMaximumsThemselvesStart()
    {
        await using var largest = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken, new HarnessOptions
        {
            Settings = new() { ["Auth:LoginProtection:MaxFailedAttempts"] = "100", ["Auth:LoginProtection:LockoutMinutes"] = "1440" },
        });
        (await largest.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task SEC17_TheDefaultsAndValuesOfOneStart()
    {
        await using var defaults = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken);
        (await defaults.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        await using var ones = await AuthApiHarness.CreateAsync(Postgres, TestContext.Current.CancellationToken, new HarnessOptions
        {
            Settings = new() { ["Auth:LoginProtection:MaxFailedAttempts"] = "1", ["Auth:LoginProtection:LockoutMinutes"] = "1" },
        });
        (await ones.Client.GetAsync("/health/live", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}
