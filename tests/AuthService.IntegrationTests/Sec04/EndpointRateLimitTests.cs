using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthService.Api.Features.ApiKeys;
using AuthService.Api.Features.EmailVerification;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Logout;
using AuthService.Api.Features.PasswordReset;
using AuthService.Api.Features.Refresh;
using AuthService.Api.Features.Subscriptions;
using AuthService.Api.Features.Tenants;
using AuthService.Api.Features.TokenExchange;
using AuthService.Api.RateLimiting;
using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec04;

/// <summary>SEC-04 (AUTH-291): the endpoints that had no rate limit have one, each with its own counter.</summary>
public sealed class EndpointRateLimitTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    protected override HarnessOptions Options => new()
    {
        Settings = new()
        {
            ["Auth:RateLimit:RefreshIpLimit"] = "2",
            ["Auth:RateLimit:LogoutIpLimit"] = "2",
            ["Auth:RateLimit:VerifyEmailIpLimit"] = "2",
            ["Auth:RateLimit:AcceptInvitationIpLimit"] = "2",
            ["Auth:RateLimit:CreateTenantUserLimit"] = "2",
            ["Auth:RateLimit:InviteUserLimit"] = "2",
            ["Auth:RateLimit:ApiKeyValidationProductLimit"] = "2",
            ["Auth:PasswordReset:IpLimit"] = "2",
        },
    };

    [Theory]
    [InlineData(RefreshEndpoints.Route)]
    [InlineData(LogoutEndpoints.Route)]
    [InlineData(EmailVerificationEndpoints.VerifyRoute)]
    [InlineData(InvitationEndpoints.AcceptRoute)]
    public async Task SEC04_AnAnonymousEndpointAnswers429WithRetryAfterOnceItsLimitIsPassed(string route)
    {
        var ct = TestContext.Current.CancellationToken;
        var body = new { refreshToken = "not-a-token", token = "not-a-token" };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await PostAsync(route, body, null, ct)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }

        await ShouldBeLimitedAsync(await PostAsync(route, body, null, ct), ct);
    }

    [Fact]
    public async Task SEC04_RefreshAndLogoutHaveTheirOwnCounters()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = new { refreshToken = "not-a-token" };
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await PostAsync(RefreshEndpoints.Route, body, null, ct);
        }

        (await PostAsync(LogoutEndpoints.Route, body, null, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task SEC04_AskingForResetLinksDoesNotUseUpTheBudgetForCompletingAReset()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await ForgotPasswordAsync("nobody@example.test", ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        await ShouldBeLimitedAsync(await ForgotPasswordAsync("nobody@example.test", ct), ct);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await ResetPasswordAsync("not-a-token", "a long enough password", ct)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }

        await ShouldBeLimitedAsync(await ResetPasswordAsync("not-a-token", "a long enough password", ct), ct);
    }

    [Fact]
    public async Task SEC04_CreatingOrganisationsIsLimitedPerPerson()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", "ana@acme.com", ct);
        await SignUpVerifiedAsync("Other Ltd", "ben@other.com", ct);
        var ana = (await LoginForTokensAsync("ana@acme.com", ct)).AccessToken;
        var ben = (await LoginForTokensAsync("ben@other.com", ct)).AccessToken;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await PostAsync(CreateTenantEndpoints.Route, new { tenantName = $"Extra {attempt}" }, ana, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        await ShouldBeLimitedAsync(await PostAsync(CreateTenantEndpoints.Route, new { tenantName = "Too many" }, ana, ct), ct);

        (await PostAsync(CreateTenantEndpoints.Route, new { tenantName = "Ben's" }, ben, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task SEC04_InvitingIsLimitedPerPerson()
    {
        var ct = TestContext.Current.CancellationToken;
        var ana = await SignUpVerifiedAsync("Acme Ltd", "ana@acme.com", ct);
        var ben = await SignUpVerifiedAsync("Other Ltd", "ben@other.com", ct);
        var anaToken = await TenantTokenAsync((await LoginForTokensAsync("ana@acme.com", ct)).AccessToken, ana.TenantId, ct);
        var benToken = await TenantTokenAsync((await LoginForTokensAsync("ben@other.com", ct)).AccessToken, ben.TenantId, ct);
        // The limiter counts before the body is looked at, so an empty invitation is enough: 400 means it got through.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await PostAsync(InvitationEndpoints.InviteRoute, new { }, anaToken, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        await ShouldBeLimitedAsync(await PostAsync(InvitationEndpoints.InviteRoute, new { }, anaToken, ct), ct);

        (await PostAsync(InvitationEndpoints.InviteRoute, new { }, benToken, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SEC04_ApiKeyValidationIsLimitedPerProduct_AndAPersonsTokenCannotUseUpAProductsBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, adminToken) = await CreatePlatformAdminAsync("ops@platform.test", ct);
        var first = await CreateActiveProductAsync(adminToken, "first-product", ct);
        var second = await CreateActiveProductAsync(adminToken, "second-product", ct);
        var body = new { key = "not-a-key" };

        // A person's token is refused by authorization and counted by address, not against any product.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await PostAsync(ApiKeyEndpoints.ValidateRoute, body, adminToken, ct);
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await PostAsync(ApiKeyEndpoints.ValidateRoute, body, first.ServiceToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await ShouldBeLimitedAsync(await PostAsync(ApiKeyEndpoints.ValidateRoute, body, first.ServiceToken, ct), ct);
        (await PostAsync(ApiKeyEndpoints.ValidateRoute, body, second.ServiceToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SEC04_APersonsProductTokenCannotUseUpTheirBudgetForOrganisationsOrInvitations()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, adminToken) = await CreatePlatformAdminAsync("ops@platform.test", ct);
        var product = await CreateActiveProductAsync(adminToken, "whatsapp-saas", ct);
        var ana = await SignUpVerifiedAsync("Acme Ltd", "ana@acme.com", ct);
        (await PostAsync(SubscriptionEndpoints.RouteFor(ana.TenantId), new { }, product.ServiceToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var identity = (await LoginForTokensAsync("ana@acme.com", ct)).AccessToken;
        var exchanged = await PostAsync(TokenExchangeEndpoints.Route, new { tenantId = ana.TenantId, applicationId = product.Id }, identity, ct);
        exchanged.StatusCode.ShouldBe(HttpStatusCode.OK);
        var productToken = (await exchanged.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("accessToken").GetString()!;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await PostAsync(CreateTenantEndpoints.Route, new { tenantName = "Refused" }, productToken, ct);
            await PostAsync(InvitationEndpoints.InviteRoute, new { }, productToken, ct);
        }

        (await PostAsync(CreateTenantEndpoints.Route, new { tenantName = "Mine" }, identity, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var tenantToken = await TenantTokenAsync(identity, ana.TenantId, ct);
        (await PostAsync(InvitationEndpoints.InviteRoute, new { }, tenantToken, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("Auth:RateLimit:RefreshIpLimit", "0", "must be at least 1")]
    [InlineData("Auth:RateLimit:InviteUserWindowMinutes", "0", "must be at least 1")]
    [InlineData("Auth:RateLimit:ApiKeyValidationProductWindowMinutes", "1441", "must be at most 1440")]
    public async Task SEC04_AnUnusableLimitStopsTheServiceAndNamesTheSetting(string key, string value, string rule)
    {
        var failure = await Should.ThrowAsync<Exception>(() => AuthApiHarness.CreateAsync(
            Postgres, TestContext.Current.CancellationToken, new HarnessOptions { Settings = new() { [key] = value } }));

        var messages = new List<string>();
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            messages.Add(inner.Message);
        }

        string.Join(" | ", messages).ShouldContain($"{key} is {value}, which {rule}.");
    }

    [Fact]
    public void SEC04_TheDefaultsAreFarAboveNormalTraffic()
    {
        var defaults = new RateLimitOptions();

        (defaults.RefreshIpLimit, defaults.RefreshIpWindowMinutes).ShouldBe((600, 1));
        (defaults.LogoutIpLimit, defaults.LogoutIpWindowMinutes).ShouldBe((300, 1));
        (defaults.VerifyEmailIpLimit, defaults.VerifyEmailIpWindowMinutes).ShouldBe((30, 1));
        (defaults.AcceptInvitationIpLimit, defaults.AcceptInvitationIpWindowMinutes).ShouldBe((30, 1));
        (defaults.CreateTenantUserLimit, defaults.CreateTenantUserWindowMinutes).ShouldBe((10, 60));
        (defaults.InviteUserLimit, defaults.InviteUserWindowMinutes).ShouldBe((100, 10));
        (defaults.ApiKeyValidationProductLimit, defaults.ApiKeyValidationProductWindowMinutes).ShouldBe((6000, 1));
    }

    private static async Task ShouldBeLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter!.Delta!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("rate_limited");
    }
}
