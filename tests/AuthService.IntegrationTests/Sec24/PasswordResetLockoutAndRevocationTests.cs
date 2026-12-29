using System.Net;
using AuthService.Api.Tokens;
using AuthService.Infrastructure.Persistence.Entities;
using AuthService.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthService.IntegrationTests.Sec24;

/// <summary>SEC-24 (AUTH-311): a password reset always ends a lockout, and revoking sessions leaves long-expired tokens to cleanup.</summary>
public sealed class PasswordResetLockoutAndRevocationTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Email = "owner@acme.com";
    private const string NewPassword = "chosen through the reset link";

    private readonly GatedHasher _hasher = new();

    protected override HarnessOptions? Options => new()
    {
        ConfigureServices = services => services.AddSingleton<IPasswordHasher<User>>(_hasher),
    };

    [Fact]
    public async Task SEC24_Concurrency_ALockThatStartsWhileTheNewPasswordIsHashedIsEndedByTheReset()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var link = await ResetLinkAsync(ct);

        _hasher.HoldNextHash();
        var resetting = ResetPasswordAsync(link, NewPassword, ct);
        await _hasher.Held.WaitAsync(TimeSpan.FromSeconds(15), ct);
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                (await LoginAsync(Email, "not the password", ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }

            await WithDbAsync(async db => (await db.Users.AsNoTracking().SingleAsync(user => user.Email == Email, ct)).LockedUntil.ShouldNotBeNull());
        }
        finally
        {
            _hasher.Release();
        }

        (await resetting).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await LoginAsync(Email, NewPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SEC24_AResetRevokesEveryUnexpiredTokenAndLeavesLongExpiredOnesToCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignUpVerifiedAsync("Acme Ltd", Email, ct);
        var live = new[] { await LoginForTokensAsync(Email, ct), await LoginForTokensAsync(Email, ct) };
        var aboutToExpire = await LoginForTokensAsync(Email, ct);
        var justExpired = await LoginForTokensAsync(Email, ct);
        var longExpired = await LoginForTokensAsync(Email, ct);
        var now = DateTimeOffset.UtcNow;
        await ExpireAsync(aboutToExpire.RefreshToken, now.AddMinutes(2), ct);
        await ExpireAsync(justExpired.RefreshToken, now.AddMinutes(-30), ct);
        await ExpireAsync(longExpired.RefreshToken, now.AddDays(-8), ct);

        (await ResetPasswordAsync(await ResetLinkAsync(ct), NewPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        foreach (var session in new[] { live[0], live[1], aboutToExpire })
        {
            (await IsRevokedAsync(session.RefreshToken, ct)).ShouldBeTrue();
        }

        // A refresh that passed its expiry check before the token expired may still be waiting to use this one.
        (await IsRevokedAsync(justExpired.RefreshToken, ct)).ShouldBeTrue();
        (await IsRevokedAsync(longExpired.RefreshToken, ct)).ShouldBeFalse("cleanup may be deleting it");
    }

    private async Task<string> ResetLinkAsync(CancellationToken ct)
    {
        (await ForgotPasswordAsync(Email, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return await WaitForResetTokenAsync(Email);
    }

    private Task ExpireAsync(string refreshToken, DateTimeOffset expiresAt, CancellationToken ct)
    {
        var hash = IdentityTokenService.Hash(refreshToken);
        return WithDbAsync(async db => (await db.RefreshTokens.Where(token => token.TokenHash == hash)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.ExpiresAt, expiresAt), ct)).ShouldBe(1));
    }

    private async Task<bool> IsRevokedAsync(string refreshToken, CancellationToken ct)
    {
        var hash = IdentityTokenService.Hash(refreshToken);
        var revoked = false;
        await WithDbAsync(async db => revoked = (await db.RefreshTokens.AsNoTracking().SingleAsync(token => token.TokenHash == hash, ct)).RevokedAt != null);
        return revoked;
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
