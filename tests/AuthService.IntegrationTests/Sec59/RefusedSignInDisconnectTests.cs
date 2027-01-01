using AuthService.Api.Features.Audit;
using AuthService.Api.Features.Login;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuthService.IntegrationTests.Sec59;

/// <summary>
/// SEC-59 (AUTH-376): a caller who hangs up just as a sign-in with the right password is refused must still leave the failed sign-in
/// in the audit log. Each test cancels the request's token as that entry is about to be saved, as a disconnect would.
/// </summary>
public sealed class RefusedSignInDisconnectTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    private readonly MeanwhilePasswordHasher _hasher = new();
    private readonly DisconnectOnFailureSave _disconnect = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services =>
        {
            services.AddSingleton<IPasswordHasher<User>>(_hasher);
            services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_disconnect));
        },
    };

    [Fact]
    public async Task SEC59_Audit_ADisconnectOnAnAccountLockedMeanwhileStillRecordsTheRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        _hasher.DuringNextVerification(() => Change("UPDATE users SET locked_until = now() + interval '10 minutes' WHERE id = $1", account.UserId));

        await LoginAndDisconnectAsync<LoginResult.InvalidCredentials>(ct);

        await ShouldHaveRecordedAsync("account_locked", account.UserId, ct);
    }

    [Fact]
    public async Task SEC59_Audit_ADisconnectOnAPasswordChangedMeanwhileStillRecordsTheRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        _hasher.DuringNextVerification(() => Change("UPDATE users SET password_hash = 'replaced' WHERE id = $1", account.UserId));

        await LoginAndDisconnectAsync<LoginResult.InvalidCredentials>(ct);

        await ShouldHaveRecordedAsync("password_changed", account.UserId, ct);
    }

    [Fact]
    public async Task SEC59_Audit_ADisconnectOnADisabledAccountStillRecordsTheRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        await WithDbAsync(db => db.TenantMemberships.Where(membership => membership.UserId == account.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(membership => membership.Status, MembershipStatus.Disabled), ct));

        await LoginAndDisconnectAsync<LoginResult.AccountDisabled>(ct);

        await ShouldHaveRecordedAsync("account_disabled", account.UserId, ct);
    }

    [Fact]
    public async Task SEC59_Audit_ADisconnectOnAnUnverifiedEmailStillRecordsTheRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        await WithDbAsync(db => db.Users.Where(user => user.Id == account.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.EmailVerifiedAt, (DateTimeOffset?)null), ct));

        await LoginAndDisconnectAsync<LoginResult.EmailNotVerified>(ct);

        await ShouldHaveRecordedAsync("email_not_verified", account.UserId, ct);
    }

    /// <summary>Signs in through the service itself, so that the test holds the request's token.</summary>
    private async Task LoginAndDisconnectAsync<TResult>(CancellationToken ct)
        where TResult : LoginResult
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _disconnect.Arm(request);

        await using var scope = Harness.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<LoginService>().LoginAsync(Email, DefaultPassword, request.Token);

        request.IsCancellationRequested.ShouldBeTrue("the disconnect has to happen for this test to mean anything");
        result.ShouldBeOfType<TResult>();
    }

    private Task ShouldHaveRecordedAsync(string detail, Guid userId, CancellationToken ct) => WithDbAsync(async db =>
    {
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(candidate => candidate.Action == AuditActions.LoginFailed, ct);
        entry.Detail.ShouldBe(detail);
        entry.ActorId.ShouldBe(userId);
    });

    private void Change(string sql, Guid userId)
    {
        using var connection = new NpgsqlConnection(Database.ConnectionString);
        connection.Open();
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(userId);
        command.ExecuteNonQuery();
    }

    /// <summary>Runs a change once the next password has been checked, before the account is locked and read again.</summary>
    private sealed class MeanwhilePasswordHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        private Action? _meanwhile;

        public void DuringNextVerification(Action change) => _meanwhile = change;

        public string HashPassword(User user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            var result = _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
            Interlocked.Exchange(ref _meanwhile, null)?.Invoke();
            return result;
        }
    }

    private sealed class DisconnectOnFailureSave : SaveChangesInterceptor
    {
        private CancellationTokenSource? _request;

        public void Arm(CancellationTokenSource request) => _request = request;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEntry>().Any(entry => entry.Entity.Action == AuditActions.LoginFailed))
            {
                Interlocked.Exchange(ref _request, null)?.Cancel();
            }

            return ValueTask.FromResult(result);
        }
    }
}
