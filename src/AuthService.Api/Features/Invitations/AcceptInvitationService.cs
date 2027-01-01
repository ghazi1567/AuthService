using AuthService.Api.Common;
using AuthService.Api.Features.Audit;
using AuthService.Api.Tokens;
using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Api.Features.Invitations;

/// <summary>Body of <c>POST /api/auth/invitations/accept</c>. A password is for a person new to the platform only.</summary>
public sealed record AcceptInvitationRequest(string? Token, string? Password);

public sealed record AcceptInvitationResponse(Guid TenantId, Guid MembershipId);

public abstract record AcceptInvitationResult
{
    public sealed record Accepted(AcceptInvitationResponse Response) : AcceptInvitationResult;

    /// <summary>Unknown, expired or already-used link, or the invitation was withdrawn. Deliberately not told apart.</summary>
    public sealed record Gone : AcceptInvitationResult;

    /// <summary>The organisation that sent the invitation is suspended, so nobody can join it now (AUTH-268). The link is not used up: it works again if the organisation is reactivated.</summary>
    public sealed record TenantSuspended : AcceptInvitationResult;

    /// <summary>A new person must choose a password, and it was missing or not acceptable.</summary>
    public sealed record PasswordInvalid(string Reason) : AcceptInvitationResult;

    /// <summary>A person who already has an account keeps their password: accepting never sets or changes one.</summary>
    public sealed record PasswordNotAllowed : AcceptInvitationResult;

    /// <summary>The invited email already has an account, so the person must be logged in to accept.</summary>
    public sealed record LoginRequired : AcceptInvitationResult;

    /// <summary>Logged in as someone other than the invited person.</summary>
    public sealed record WrongUser : AcceptInvitationResult;
}

/// <summary>
/// TEN-08: accepts an invitation. A new person chooses a password and their email counts as verified, since the link proved they
/// own it. An existing user accepts while logged in as the invited email, and keeps their password.
/// </summary>
public sealed class AcceptInvitationService(
    AuthDbContext db,
    IPasswordHasher<User> passwordHasher,
    AuditLog audit,
    TimeProvider timeProvider)
{
    public async Task<AcceptInvitationResult> AcceptAsync(string token, string? password, Guid? callerUserId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var hash = SecretToken.Hash(token);

        var invitation = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);
        if (invitation is null || invitation.UsedAt is not null || invitation.ExpiresAt <= now)
        {
            return new AcceptInvitationResult.Gone();
        }

        var membership = await db.TenantMemberships.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.TenantId == invitation.TenantId && candidate.Id == invitation.MembershipId, cancellationToken);
        // Null when the invitation was withdrawn since it was read.
        if (membership is null || membership.Status != MembershipStatus.Invited)
        {
            return new AcceptInvitationResult.Gone();
        }

        // Checked before anything is used up or any password is hashed: a suspended organisation takes nobody new.
        if (await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == membership.TenantId && tenant.Status == TenantStatus.Suspended, cancellationToken))
        {
            return new AcceptInvitationResult.TenantSuspended();
        }

        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.Id == membership.UserId, cancellationToken);
        if (user is null)
        {
            // The invitation was withdrawn since it was read, and the person who existed only because of it went with it.
            return new AcceptInvitationResult.Gone();
        }

        // The slow hash is computed before the transaction, so locks are held only briefly. What was read so far only says whether to
        // compute it: the invitation, the membership and the password are read again inside the transaction (SEC-19).
        string? newHash = null;
        if (user.PasswordHash is null)
        {
            if (PasswordPolicy.Validate(password) is { } reason)
            {
                return new AcceptInvitationResult.PasswordInvalid(reason);
            }

            newHash = passwordHasher.HashPassword(user, password!);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // First, as everywhere that changes a password or ends sessions (SEC-01), so a reset cannot land between the checks and the write.
        await db.LockUserAsync(user.Id, cancellationToken);

        // Fresh, because hashing and waiting for the lock take time, and the invitation may have expired meanwhile.
        now = timeProvider.GetUtcNow();

        // A link that was used, replaced by a resend, withdrawn or has expired is gone, whatever else changed.
        var stillOpen = await db.Invitations.AsNoTracking().AnyAsync(
                candidate => candidate.TenantId == invitation.TenantId && candidate.Id == invitation.Id
                    && candidate.TokenHash == hash && candidate.UsedAt == null && candidate.ExpiresAt > now,
                cancellationToken)
            && await db.TenantMemberships.AsNoTracking().AnyAsync(
                candidate => candidate.TenantId == invitation.TenantId && candidate.Id == membership.Id && candidate.Status == MembershipStatus.Invited,
                cancellationToken);
        if (!stillOpen)
        {
            return new AcceptInvitationResult.Gone();
        }

        // Asked again, because a suspension may have landed while the password was hashed (SEC-38). The share lock holds off one that
        // starts now until this acceptance has committed, and waits for one still being saved.
        var tenant = await db.Tenants
            .FromSqlInterpolated($"SELECT * FROM tenants WHERE id = {membership.TenantId} FOR SHARE")
            .AsNoTracking()
            .SingleAsync(cancellationToken);
        if (tenant.Status == TenantStatus.Suspended)
        {
            return new AcceptInvitationResult.TenantSuspended();
        }

        user = await db.Users.SingleAsync(candidate => candidate.Id == membership.UserId, cancellationToken);
        var isNewPerson = user.PasswordHash is null;
        if (isNewPerson)
        {
            // Only if a password was removed since the first read, which nothing does.
            if (newHash is null)
            {
                return new AcceptInvitationResult.Gone();
            }
        }
        else
        {
            // These are checked before the link is used up, so a mistake leaves the invitation as it was. A person who set a password
            // while this request ran, through a reset link, lands here too: their password is never overwritten.
            if (callerUserId is null)
            {
                return new AcceptInvitationResult.LoginRequired();
            }

            if (callerUserId != user.Id)
            {
                return new AcceptInvitationResult.WrongUser();
            }

            if (password is not null)
            {
                return new AcceptInvitationResult.PasswordNotAllowed();
            }
        }

        // Claim the link with one conditional update, so two simultaneous acceptances cannot both succeed.
        var claimed = await db.Invitations
            .Where(candidate => candidate.TenantId == invitation.TenantId && candidate.Id == invitation.Id
                && candidate.TokenHash == hash && candidate.UsedAt == null && candidate.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.UsedAt, now), cancellationToken);
        if (claimed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new AcceptInvitationResult.Gone();
        }

        // Only an Invited membership becomes Active: one disabled since the invitation was sent stays Disabled.
        var activated = await db.TenantMemberships
            .Where(candidate => candidate.TenantId == invitation.TenantId && candidate.Id == membership.Id && candidate.Status == MembershipStatus.Invited)
            .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.Status, MembershipStatus.Active), cancellationToken);
        if (activated == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new AcceptInvitationResult.Gone();
        }

        if (isNewPerson)
        {
            user.PasswordHash = newHash;
            user.EmailVerifiedAt ??= now;
        }

        audit.Record(AuditActions.InvitationAccepted, AuditActor.User(user.Id), membership.TenantId, membership.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new AcceptInvitationResult.Accepted(new AcceptInvitationResponse(membership.TenantId, membership.Id));
    }
}
