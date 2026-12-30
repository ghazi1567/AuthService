using AuthService.Api.Features.Accounts;
using AuthService.Api.Features.Audit;
using AuthService.Api.Observability;
using AuthService.Api.Tokens;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthService.Api.Features.Login;

public abstract record LoginResult
{
    public sealed record Succeeded(LoginResponse Response) : LoginResult;

    /// <summary>
    /// Wrong password, unknown email, an account with no password yet, or a locked account. Deliberately not told apart.
    /// </summary>
    public sealed record InvalidCredentials : LoginResult;

    public sealed record AccountDisabled : LoginResult;

    public sealed record EmailNotVerified : LoginResult;
}

/// <summary>
/// TEN-02: checks a person's email and password and issues an identity access token and a refresh token.
/// TEN-12: counts wrong passwords and locks the account after too many in a row.
/// </summary>
public sealed class LoginService(
    AuthDbContext db,
    IPasswordHasher<User> passwordHasher,
    IdentityTokenService tokens,
    IOptions<LoginProtectionOptions> options,
    AuditLog audit,
    TimeProvider timeProvider,
    AuthMetrics metrics,
    ILogger<LoginService> logger)
{
    // Hashed once so an unknown email still costs one password check: response time must not reveal whether an email exists.
    private static readonly User DummyUser = new() { Email = "dummy@invalid" };
    private static readonly string DummyHash = new PasswordHasher<User>().HashPassword(DummyUser, "not-a-real-password");

    public async Task<LoginResult> LoginAsync(string email, string password, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.Email == email, cancellationToken);

        if (user?.PasswordHash is null)
        {
            passwordHasher.VerifyHashedPassword(DummyUser, DummyHash, password);

            // Nobody to name, and the email that was tried is not recorded. Not cancellable: hanging up during the check must
            // not keep the attempt out of the audit log (SEC-54).
            await RecordFailureAsync(AuditActor.Anonymous, "unknown_account", CancellationToken.None);
            return new LoginResult.InvalidCredentials();
        }

        // A locked account is refused whatever password is entered, even the right one, with the same answer as a wrong
        // password. The check below still costs one password hash, so how long the answer takes does not give the lock away.
        // Attempts during a lock are not counted, so they cannot extend it.
        if (user.LockedUntil is { } lockedUntil && lockedUntil > now)
        {
            passwordHasher.VerifyHashedPassword(DummyUser, DummyHash, password);
            await RecordFailureAsync(AuditActor.User(user.Id), "account_locked", CancellationToken.None);
            return new LoginResult.InvalidCredentials();
        }

        if (passwordHasher.VerifyHashedPassword(user, user.PasswordHash, password) == PasswordVerificationResult.Failed)
        {
            await RegisterFailureAsync(user.Id, now, cancellationToken);
            return new LoginResult.InvalidCredentials();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockUserAsync(user.Id, cancellationToken);

        // The account and the password were checked before the lock was taken, so both are read again under it.
        var current = await db.Users.AsNoTracking()
            .Where(candidate => candidate.Id == user.Id)
            .Select(candidate => new { candidate.PasswordHash, candidate.FailedLoginCount, candidate.LockedUntil })
            .SingleAsync(cancellationToken);

        // Wrong passwords sent alongside this one may have locked the account meanwhile (SEC-18). Then this attempt is refused like
        // any other during a lock, and the lock stays.
        if (current.LockedUntil is { } lockedMeanwhile && lockedMeanwhile > now)
        {
            await RecordFailureAsync(AuditActor.User(user.Id), "account_locked", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LoginResult.InvalidCredentials();
        }

        // If the password has been reset since, the one entered is now an old one.
        if (!string.Equals(current.PasswordHash, user.PasswordHash, StringComparison.Ordinal))
        {
            await RecordFailureAsync(AuditActor.User(user.Id), "password_changed", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LoginResult.InvalidCredentials();
        }

        // A right password ends the run of failures (and any lock that has run out).
        if (current.FailedLoginCount > 0 || current.LockedUntil is not null)
        {
            await db.Users
                .Where(candidate => candidate.Id == user.Id)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(candidate => candidate.FailedLoginCount, 0)
                        .SetProperty(candidate => candidate.LockedUntil, (DateTimeOffset?)null),
                    cancellationToken);
        }

        // Past this point the password was right, so telling the person why they cannot log in leaks nothing to a guesser.
        var memberships = await db.ListMembershipsAsync(user.Id, cancellationToken);

        if (AccountAccess.IsDisabled(memberships.ConvertAll(membership => membership.Status)))
        {
            await RecordFailureAsync(AuditActor.User(user.Id), "account_disabled", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LoginResult.AccountDisabled();
        }

        if (user.EmailVerifiedAt is null)
        {
            await RecordFailureAsync(AuditActor.User(user.Id), "email_not_verified", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LoginResult.EmailNotVerified();
        }

        var accessToken = tokens.CreateAccessToken(user.Id, now);
        var refreshToken = tokens.CreateRefreshToken(user.Id, now);

        db.RefreshTokens.Add(refreshToken.Entity);

        // Saved together with the session it describes.
        audit.Record(AuditActions.LoginSucceeded, AuditActor.User(user.Id));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new LoginResult.Succeeded(new LoginResponse(
            accessToken.Value,
            "Bearer",
            (int)(accessToken.ExpiresAt - now).TotalSeconds,
            refreshToken.Value,
            memberships));
    }

    /// <summary>
    /// Counts one wrong password and, when it is the last one allowed, locks the account and starts the count again. One
    /// UPDATE does both, so simultaneous wrong passwords cannot be miscounted or slip past the limit.
    /// </summary>
    private async Task RegisterFailureAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var max = settings.MaxFailedAttempts;
        var lockUntil = now.AddMinutes(settings.LockoutMinutes);

        await db.Users
            .Where(candidate => candidate.Id == userId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(candidate => candidate.FailedLoginCount, candidate => candidate.FailedLoginCount + 1 >= max ? 0 : candidate.FailedLoginCount + 1)
                    .SetProperty(candidate => candidate.LockedUntil, candidate => candidate.FailedLoginCount + 1 >= max ? lockUntil : candidate.LockedUntil),
                cancellationToken);

        var lockedUntil = await db.Users.AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => candidate.LockedUntil)
            .SingleAsync(cancellationToken);

        audit.Record(AuditActions.LoginFailed, AuditActor.User(userId), detail: "wrong_password");
        metrics.RecordLoginFailure("wrong_password");

        // Postgres stores microseconds and .NET keeps finer ticks, so compare with a tolerance, not for equality.
        if (lockedUntil is { } storedLockedUntil && (storedLockedUntil - lockUntil).Duration() < TimeSpan.FromMilliseconds(1))
        {
            audit.Record(AuditActions.AccountLocked, AuditActor.User(userId), detail: "too_many_failed_logins");

            // Logged by user id, never by email.
            logger.LogWarning(
                "Account {UserId} locked for {LockoutMinutes} minutes after {MaxFailedAttempts} failed logins.",
                userId, settings.LockoutMinutes, max);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Records a refused login. Saved at once: there is no other change for it to wait for.</summary>
    private async Task RecordFailureAsync(AuditActor actor, string detail, CancellationToken cancellationToken)
    {
        audit.Record(AuditActions.LoginFailed, actor, detail: detail);
        metrics.RecordLoginFailure(detail);
        await db.SaveChangesAsync(cancellationToken);
    }
}
