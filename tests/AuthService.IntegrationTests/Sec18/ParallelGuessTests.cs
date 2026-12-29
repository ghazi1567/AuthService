using System.Net;
using AuthService.Api.Features.Audit;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec18;

/// <summary>
/// SEC-18 (AUTH-305): a password check that was already running when the account was locked must not get in, or clear the lock.
/// Each test holds a right-password sign-in after its check, lets wrong passwords lock the account, and only then lets it go.
/// </summary>
public sealed class ParallelGuessTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    private readonly GatedPasswordHasher _hasher = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.AddSingleton<IPasswordHasher<User>>(_hasher),
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SEC18_Concurrency_ARightPasswordCheckedBeforeTheLockIsRefusedAndTheLockStays(bool emailVerified)
    {
        var ct = TestContext.Current.CancellationToken;
        if (emailVerified)
        {
            await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        }
        else
        {
            (await SignUpAsync("Acme Ltd", Email, DefaultPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        _hasher.HoldNextVerification();
        var signingIn = LoginAsync(Email, DefaultPassword, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            // The default limit of five.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                (await LoginAsync(Email, "not the password", ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }
        }
        finally
        {
            _hasher.Release();
        }

        var response = await signingIn;

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "an unverified email must not be told its password was right either");
        (await ReadProblemAsync(response, ct)).Code.ShouldBe("invalid_credentials");
        await WithDbAsync(async db =>
        {
            var user = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Email == Email, ct);
            user.LockedUntil.ShouldNotBeNull();
            user.LockedUntil.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
            (await db.RefreshTokens.CountAsync(ct)).ShouldBe(0, "no session may be created on a locked account");
            (await db.AuditEntries.CountAsync(entry => entry.Action == AuditActions.LoginSucceeded, ct)).ShouldBe(0);
            (await db.AuditEntries.CountAsync(entry => entry.Detail == "account_locked", ct)).ShouldBe(1);
        });
    }
}
