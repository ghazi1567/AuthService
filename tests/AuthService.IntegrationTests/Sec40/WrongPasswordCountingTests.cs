using System.Net;
using AuthService.Api.Features.Audit;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec40;

/// <summary>SEC-40 (AUTH-330): a wrong password is counted and audited in one transaction, and only while it still applies.</summary>
public sealed class WrongPasswordCountingTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";
    private const string Wrong = "not the password";

    private readonly GatedPasswordHasher _hasher = new();
    private readonly FailingLockAudit _failingAudit = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services =>
        {
            services.AddSingleton<IPasswordHasher<User>>(_hasher);
            services.ConfigureDbContext<AuthDbContext>(options => options.AddInterceptors(_failingAudit));
        },
    };

    [Fact]
    public async Task SEC40_Concurrency_AWrongPasswordThatFinishesAfterALockStartedIsNotCounted()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);

        _hasher.HoldNextVerification();
        var late = LoginAsync(Email, Wrong, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        User locked;
        try
        {
            await FailAsync(5, ct);
            locked = await UserAsync(ct);
        }
        finally
        {
            _hasher.Release();
        }

        (await late).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var after = await UserAsync(ct);
        after.LockedUntil.ShouldNotBeNull().ShouldBe(locked.LockedUntil!.Value);
        after.FailedLoginCount.ShouldBe(0);
        (await AuditCountAsync(AuditActions.AccountLocked, null, ct)).ShouldBe(1);
        (await AuditCountAsync(AuditActions.LoginFailed, "account_locked", ct)).ShouldBe(1);
    }

    [Fact]
    public async Task SEC40_ALockAndItsAuditEntryAreSavedTogetherOrNotAtAll()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        await FailAsync(4, ct);

        _failingAudit.Armed = true;
        (await LoginAsync(Email, Wrong, ct)).StatusCode.ShouldBe(HttpStatusCode.InternalServerError);

        var user = await UserAsync(ct);
        user.LockedUntil.ShouldBeNull();
        user.FailedLoginCount.ShouldBe(4);
        (await AuditCountAsync(AuditActions.AccountLocked, null, ct)).ShouldBe(0);
        (await AuditCountAsync(AuditActions.LoginFailed, "wrong_password", ct)).ShouldBe(4);
    }

    [Fact]
    public async Task SEC40_Concurrency_AWrongPasswordCheckedAgainstAPasswordSinceResetIsNotCounted()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);

        _hasher.HoldNextVerification();
        var late = LoginAsync(Email, Wrong, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            (await ForgotPasswordAsync(Email, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await ResetPasswordAsync(await WaitForResetTokenAsync(Email), "chosen through the reset link", ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            _hasher.Release();
        }

        (await late).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await UserAsync(ct)).FailedLoginCount.ShouldBe(0);
        (await AuditCountAsync(AuditActions.LoginFailed, "password_changed", ct)).ShouldBe(1);
        (await AuditCountAsync(AuditActions.LoginFailed, "wrong_password", ct)).ShouldBe(0);
    }

    [Fact]
    public async Task SEC40_Concurrency_SimultaneousWrongPasswordsAreCountedExactly()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);

        var responses = await Task.WhenAll(LoginAsync(Email, Wrong, ct), LoginAsync(Email, Wrong, ct));

        responses.ShouldAllBe(response => response.StatusCode == HttpStatusCode.Unauthorized);
        (await UserAsync(ct)).FailedLoginCount.ShouldBe(2);
        (await AuditCountAsync(AuditActions.LoginFailed, "wrong_password", ct)).ShouldBe(2);
    }

    [Fact]
    public async Task SEC40_Concurrency_GuessesSentTogetherStartExactlyOneLock()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        await FailAsync(4, ct);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => LoginAsync(Email, Wrong, ct)));

        (await UserAsync(ct)).FailedLoginCount.ShouldBe(0);
        (await AuditCountAsync(AuditActions.AccountLocked, null, ct)).ShouldBe(1);
        (await AuditCountAsync(AuditActions.LoginFailed, "wrong_password", ct)).ShouldBe(5);
        (await AuditCountAsync(AuditActions.LoginFailed, "account_locked", ct)).ShouldBe(5);
    }

    [Fact]
    public async Task SEC40_AWrongPasswordIsCountedEvenIfTheCallerHangsUp()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _hasher.HoldNextVerification();
        var guessing = LoginAsync(Email, Wrong, caller.Token);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            await caller.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => guessing);
        }
        finally
        {
            _hasher.Release();
        }

        await Eventually.UntilAsync(async () => (await UserAsync(ct)).FailedLoginCount == 1, "the guess is counted");
    }

    private async Task FailAsync(int times, CancellationToken ct)
    {
        for (var attempt = 0; attempt < times; attempt++)
        {
            (await LoginAsync(Email, Wrong, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    private async Task<User> UserAsync(CancellationToken ct)
    {
        User? user = null;
        await WithDbAsync(async db => user = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Email == Email, ct));
        return user!;
    }

    private async Task<int> AuditCountAsync(string action, string? detail, CancellationToken ct)
    {
        var count = 0;
        await WithDbAsync(async db => count = await db.AuditEntries.CountAsync(
            entry => entry.Action == action && (detail == null || entry.Detail == detail), ct));
        return count;
    }

    /// <summary>Makes saving the entry that says an account was locked fail, as a dropped connection or a cancelled request would.</summary>
    private sealed class FailingLockAudit : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<AuditEntry>().Any(entry => entry.Entity.Action == AuditActions.AccountLocked))
            {
                throw new InvalidOperationException("Saving the lock's audit entry failed.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
