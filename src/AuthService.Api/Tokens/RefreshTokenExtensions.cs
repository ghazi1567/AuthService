using AuthService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Api.Tokens;

public static class RefreshTokenExtensions
{
    /// <summary>
    /// How long after its expiry a token is still revoked with the rest. A refresh that passed its expiry check just before may still
    /// be waiting for the user lock, or be on an instance whose clock is behind, and must find the token revoked. Cleanup only removes
    /// tokens days after they expire.
    /// </summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromHours(1);

    /// <summary>
    /// Makes every flow that issues or revokes one person's refresh tokens take turns (SEC-01). Without it, a revocation
    /// cannot see the token a refresh or sign-in is still saving, and that token survives. Call it inside a transaction, before
    /// anything else that locks a row: it is the only lock these flows share, so taking it first means they cannot deadlock.
    /// <c>NO KEY</c> leaves inserts that only reference the user, such as a new reset link, free to carry on.
    /// </summary>
    public static Task<int> LockUserAsync(this AuthDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM users WHERE id = {userId} FOR NO KEY UPDATE", cancellationToken);

    /// <summary>
    /// Whether the session still has anything to revoke. Safe to ask without <see cref="LockUserAsync"/>: a refresh in
    /// progress leaves the token it is replacing unrevoked until the next one is committed, and a session with no unrevoked
    /// token can never get one again. Lets a request for a session that is already over skip the lock and not queue behind it.
    /// </summary>
    public static Task<bool> HasUnrevokedRefreshTokenAsync(
        this AuthDbContext db,
        Guid familyId,
        CancellationToken cancellationToken) =>
        db.RefreshTokens.AnyAsync(token => token.FamilyId == familyId && token.RevokedAt == null, cancellationToken);

    /// <summary>
    /// Ends one login session: revokes every still-usable refresh token in the family. Safe to repeat. A family belongs to
    /// a single login, so other devices' sessions are untouched. Call <see cref="LockUserAsync"/> first.
    /// </summary>
    public static Task<int> RevokeRefreshTokenFamilyAsync(
        this AuthDbContext db,
        Guid familyId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.RefreshTokens
            .Where(token => token.FamilyId == familyId && token.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, now), cancellationToken);

    /// <summary>
    /// Ends every login session of one person on every device, for example after a password reset. Safe to repeat.
    /// Call <see cref="LockUserAsync"/> first. Long-expired tokens are left alone: they cannot be used, and cleanup may be deleting
    /// them, which could deadlock with this (SEC-24).
    /// </summary>
    public static Task<int> RevokeAllRefreshTokensAsync(
        this AuthDbContext db,
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var expiredBefore = now - ExpiryMargin;
        return db.RefreshTokens
            .Where(token => token.UserId == userId && token.RevokedAt == null && token.ExpiresAt > expiredBefore)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, now), cancellationToken);
    }
}
