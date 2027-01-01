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
            // Not cancellable: hanging up must not be a way to guess without being counted.
            await RegisterFailureAsync(user.Id, user.PasswordHash, now, CancellationToken.None);
            return new LoginResult.InvalidCredentials();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockUserAsync(user.Id, cancellationToken);

        var current = await ReadUnderLockAsync(user.Id, cancellationToken);
        if (await RefuseIfOvertakenAsync(user.Id, current, user.PasswordHash, now, cancellationToken))
        {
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

        if (AccountAccess.IsDisabled(await db.ListAcceptedStatusesAsync(user.Id, cancellationToken)))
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

    private sealed record LockedState(string? PasswordHash, int FailedLoginCount, DateTimeOffset? LockedUntil);

    /// <summary>The account and the password were checked before the user lock was taken, so both are read again under it.</summary>
    private Task<LockedState> ReadUnderLockAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new LockedState(candidate.PasswordHash, candidate.FailedLoginCount, candidate.LockedUntil))
            .SingleAsync(cancellationToken);

    /// <summary>
    /// Refuses, and records why, an attempt whose check no longer says anything about the account. Right and wrong passwords both
    /// come through here, so under a fresh lock they leave the same trace and neither is counted.
    /// </summary>
    private async Task<bool> RefuseIfOvertakenAsync(
        Guid userId, LockedState current, string checkedHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Wrong passwords sent alongside this one may have locked the account meanwhile (SEC-18). The lock stays as it is.
        if (current.LockedUntil is { } lockedMeanwhile && lockedMeanwhile > now)
        {
            await RecordFailureAsync(AuditActor.User(userId), "account_locked", cancellationToken);
            return true;
        }

        // If the password has been reset since, the one entered was checked against an old one.
        if (!string.Equals(current.PasswordHash, checkedHash, StringComparison.Ordinal))
        {
            await RecordFailureAsync(AuditActor.User(userId), "password_changed", cancellationToken);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Counts one wrong password and, when it is the last one allowed, locks the account and starts the count again. The user
    /// lock makes simultaneous attempts take turns, so none is miscounted or slips past the limit, and the count and its audit
    /// entries are committed together (SEC-40).
    /// </summary>
    private async Task RegisterFailureAsync(Guid userId, string checkedHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.LockUserAsync(userId, cancellationToken);

        var current = await ReadUnderLockAsync(userId, cancellationToken);
        if (await RefuseIfOvertakenAsync(userId, current, checkedHash, now, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var settings = options.Value;
        var startsLock = current.FailedLoginCount + 1 >= settings.MaxFailedAttempts;
        var failedCount = startsLock ? 0 : current.FailedLoginCount + 1;
        var lockedUntil = startsLock ? now.AddMinutes(settings.LockoutMinutes) : current.LockedUntil;

        await db.Users
            .Where(candidate => candidate.Id == userId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(candidate => candidate.FailedLoginCount, failedCount)
                    .SetProperty(candidate => candidate.LockedUntil, lockedUntil),
                cancellationToken);

        if (startsLock)
        {
            audit.Record(AuditActions.AccountLocked, AuditActor.User(userId), detail: "too_many_failed_logins");
        }

        await RecordFailureAsync(AuditActor.User(userId), "wrong_password", cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (startsLock)
        {
            // Logged by user id, never by email.
            logger.LogWarning(
                "Account {UserId} locked for {LockoutMinutes} minutes after {MaxFailedAttempts} failed logins.",
                userId, settings.LockoutMinutes, settings.MaxFailedAttempts);
        }
    }

    /// <summary>Records a refused login, and saves it with anything else waiting to be saved.</summary>
    private async Task RecordFailureAsync(AuditActor actor, string detail, CancellationToken cancellationToken)
    {
        audit.Record(AuditActions.LoginFailed, actor, detail: detail);
        metrics.RecordLoginFailure(detail);
        await db.SaveChangesAsync(cancellationToken);
    }
}
