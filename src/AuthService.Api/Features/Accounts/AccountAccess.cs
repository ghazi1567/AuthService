using AuthService.Infrastructure.Persistence;
using AuthService.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Api.Features.Accounts;

public static class AccountAccess
{
    /// <summary>
    /// "Disabled" is a property of memberships (TEN-07), not of the person. A person who has joined at least one tenant
    /// but has no usable membership left is treated as disabled: they cannot log in or refresh a session.
    /// Pass only the memberships they accepted, from <see cref="ListAcceptedStatusesAsync"/>.
    /// </summary>
    public static bool IsDisabled(IReadOnlyCollection<MembershipStatus> acceptedStatuses) =>
        acceptedStatuses.Count > 0 && acceptedStatuses.All(status => status == MembershipStatus.Disabled);

    /// <summary>
    /// The statuses of the memberships this person accepted, in every tenant. An invitation nobody accepted is left out (SEC-34):
    /// an admin can send and disable one without the person's knowledge, so it must neither block them nor keep a removed person in.
    /// </summary>
    public static Task<List<MembershipStatus>> ListAcceptedStatusesAsync(this AuthDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.TenantMemberships
            .Where(membership => membership.UserId == userId
                && (membership.Status == MembershipStatus.Active
                    // Disabled with an unused link was never accepted (AUTH-295). No invitation at all means there was nothing to accept.
                    || (membership.Status == MembershipStatus.Disabled && !db.Invitations.Any(invitation =>
                        invitation.TenantId == membership.TenantId && invitation.MembershipId == membership.Id && invitation.UsedAt == null))))
            .Select(membership => membership.Status)
            .ToListAsync(cancellationToken);
}
