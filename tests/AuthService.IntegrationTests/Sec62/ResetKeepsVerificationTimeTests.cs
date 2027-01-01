using System.Net;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec62;

/// <summary>SEC-62 (AUTH-381): an email verified while a password reset runs keeps the time it was verified.</summary>
public sealed class ResetKeepsVerificationTimeTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";

    private readonly GatedHasher _hasher = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.AddSingleton<IPasswordHasher<User>>(_hasher),
    };

    [Fact]
    public async Task SEC62_Concurrency_AVerificationCommittedWhileAResetRunsKeepsItsTime()
    {
        var ct = TestContext.Current.CancellationToken;
        (await SignUpAsync("Acme Ltd", Email, DefaultPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var verification = await WaitForVerificationTokenAsync(Email);
        (await ForgotPasswordAsync(Email, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var link = await WaitForResetTokenAsync(Email);

        // The reset has read the account as unverified and is hashing the new password, before it locks anything.
        _hasher.HoldNextHash();
        var resetting = ResetPasswordAsync(link, "chosen through the reset link", ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        DateTimeOffset? verifiedAt;
        try
        {
            (await VerifyEmailLinkAsync(verification, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            verifiedAt = await VerifiedAtAsync(ct);
        }
        finally
        {
            _hasher.Release();
        }

        (await resetting).StatusCode.ShouldBe(HttpStatusCode.OK);
        verifiedAt.ShouldNotBeNull();
        (await VerifiedAtAsync(ct)).ShouldBe(verifiedAt);
    }

    private async Task<DateTimeOffset?> VerifiedAtAsync(CancellationToken ct)
    {
        DateTimeOffset? verifiedAt = null;
        await WithDbAsync(async db => verifiedAt = (await db.Users.AsNoTracking().SingleAsync(user => user.Email == Email, ct)).EmailVerifiedAt);
        return verifiedAt;
    }

    /// <summary>Holds the next password hash once it has been computed, so a test can act while a reset is in progress.</summary>
    private sealed class GatedHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Held => _held.Task;

        public void HoldNextHash() => Volatile.Write(ref _armed, 1);

        public void Release() => _release.Set();

        public string HashPassword(User user, string password)
        {
            var result = _inner.HashPassword(user, password);
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _held.SetResult();
                _release.Wait(TimeSpan.FromSeconds(30));
            }

            return result;
        }

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword) =>
            _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}
