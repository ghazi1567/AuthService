using AuthService.Api.Tokens;
using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec29;

/// <summary>SEC-29 (AUTH-318): a signing-key refresh interval the worker cannot wait for stops the deployment.</summary>
public sealed class SigningKeyRefreshSettingsTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    [Theory]
    [InlineData("86401")]
    [InlineData("2147483647")]
    public async Task SEC29_ARefreshIntervalAboveTheMaximumStopsTheServiceAndNamesTheSetting(string value)
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { ["Auth:Tokens:SigningKeyRefreshSeconds"] = value } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain($"Auth:Tokens:SigningKeyRefreshSeconds is {value}, which must be at most 86400.");
    }

    [Fact]
    public async Task SEC29_TheMaximumStartsAndTheDefaultIsWellBelowIt()
    {
        new IdentityTokenOptions().SigningKeyRefreshSeconds.ShouldBe(60);
        new IdentityTokenOptions().Problems().ShouldBeEmpty();

        await using var harness = await AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { ["Auth:Tokens:SigningKeyRefreshSeconds"] = "86400" } });

        (await harness.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}
