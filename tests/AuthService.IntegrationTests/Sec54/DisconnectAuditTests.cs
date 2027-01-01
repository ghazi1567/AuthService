using AuthService.Api.Features.Audit;
using AuthService.Api.Features.Login;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec54;

/// <summary>
/// SEC-54 (AUTH-370): a caller who hangs up while the password is being checked must still leave the failed sign-in in the
/// audit log. Each test cancels the request's token during the hash check, as a disconnect does.
/// </summary>
public sealed class DisconnectAuditTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private readonly DisconnectingPasswordHasher _hasher = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.AddSingleton<IPasswordHasher<User>>(_hasher),
    };

    [Fact]
    public async Task SEC54_Audit_ADisconnectOnAnUnknownAccountStillRecordsTheFailure()
    {
        var ct = TestContext.Current.CancellationToken;

        await LoginAndDisconnectAsync("nobody@acme.com", ct);

        await WithDbAsync(async db =>
        {
            var entry = await db.AuditEntries.AsNoTracking().SingleAsync(candidate => candidate.Action == AuditActions.LoginFailed, ct);
            entry.Detail.ShouldBe("unknown_account");
            entry.ActorId.ShouldBeNull();
        });
    }

    [Fact]
    public async Task SEC54_Audit_ADisconnectOnALockedAccountStillRecordsTheFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await SignUpVerifiedAsync("Acme Ltd", "owner@acme.com", ct);
        await WithDbAsync(db => db.Users
            .Where(user => user.Id == account.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LockedUntil, DateTimeOffset.UtcNow.AddMinutes(10)), ct));

        await LoginAndDisconnectAsync("owner@acme.com", ct);

        await WithDbAsync(async db =>
        {
            var entry = await db.AuditEntries.AsNoTracking().SingleAsync(candidate => candidate.Action == AuditActions.LoginFailed, ct);
            entry.Detail.ShouldBe("account_locked");
            entry.ActorId.ShouldBe(account.UserId);
        });
    }

    /// <summary>Signs in through the service itself, with a token that is cancelled once the password has been checked.</summary>
    private async Task LoginAndDisconnectAsync(string email, CancellationToken ct)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _hasher.DisconnectDuringNextVerification(request);

        await using var scope = Harness.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<LoginService>().LoginAsync(email, DefaultPassword, request.Token);

        request.IsCancellationRequested.ShouldBeTrue("the disconnect has to happen for this test to mean anything");
        result.ShouldBeOfType<LoginResult.InvalidCredentials>();
    }

    private sealed class DisconnectingPasswordHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        private CancellationTokenSource? _request;

        public void DisconnectDuringNextVerification(CancellationTokenSource request) => _request = request;

        public string HashPassword(User user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            var result = _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
            Interlocked.Exchange(ref _request, null)?.Cancel();
            return result;
        }
    }
}
