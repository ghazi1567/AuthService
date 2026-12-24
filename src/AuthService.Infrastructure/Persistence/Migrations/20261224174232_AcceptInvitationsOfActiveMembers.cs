using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AcceptInvitationsOfActiveMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AUTH-295: from now on an unused invitation means "never accepted". People who are already Active count as having
            // accepted, including any who got there by being disabled and enabled, so their invitation is marked used.
            migrationBuilder.Sql(
                """
                UPDATE invitations AS invitation
                SET used_at = now()
                FROM tenant_memberships AS membership
                WHERE membership.id = invitation.membership_id
                  AND membership.tenant_id = invitation.tenant_id
                  AND membership.status = 'Active'
                  AND invitation.used_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: the rows marked here cannot be told apart from accepted ones, and the earlier code reads neither.
        }
    }
}
