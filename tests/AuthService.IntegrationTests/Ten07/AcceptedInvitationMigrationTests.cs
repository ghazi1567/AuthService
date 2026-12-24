using AuthService.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AuthService.IntegrationTests.Ten07;

/// <summary>AUTH-295: how rows written before the change are classified.</summary>
public sealed class AcceptedInvitationMigrationTests(PostgresContainerFixture postgres)
{
    [Fact]
    public async Task TEN07_TheMigrationMarksOnlyTheInvitationsOfActiveMembersAsAccepted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(ct);
        await using var context = database.CreateDbContext();
        var migrations = context.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(name => name.EndsWith("_AcceptInvitationsOfActiveMembers", StringComparison.Ordinal));
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[index - 1], ct);

        // One membership of each status, each with an invitation nobody used.
        await PostgresContainerFixture.ExecuteAsync(
            database.ConnectionString,
            """
            INSERT INTO tenants (id, name, status, created_at) VALUES ('00000000-0000-0000-0000-000000000001', 'Acme', 'Active', now());
            INSERT INTO users (id, email, created_at, is_platform_admin, failed_login_count)
                SELECT gen_random_uuid(), status || '@acme.test', now(), false, 0 FROM unnest(ARRAY['Active', 'Disabled', 'Invited']) AS status;
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status, created_at)
                SELECT gen_random_uuid(), '00000000-0000-0000-0000-000000000001', id, split_part(email, '@', 1), now() FROM users;
            INSERT INTO invitations (id, tenant_id, membership_id, invited_by_user_id, token_hash, created_at, last_sent_at, expires_at)
                SELECT gen_random_uuid(), tenant_id, id, user_id, upper(md5(id::text) || md5(id::text)), now(), now(), now() FROM tenant_memberships;
            """,
            ct);

        await migrator.MigrateAsync(migrations[index], ct);

        var accepted = await PostgresContainerFixture.ScalarAsync(
            database.ConnectionString,
            """
            SELECT string_agg(m.status, ',') FROM invitations i JOIN tenant_memberships m ON m.id = i.membership_id
            WHERE i.used_at IS NOT NULL
            """,
            ct);
        accepted.ShouldBe("Active");
    }
}
