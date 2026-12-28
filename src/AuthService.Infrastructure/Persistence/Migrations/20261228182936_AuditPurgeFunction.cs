using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthService.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// SEC-28 (AUTH-317): the function audit retention deletes through, so the role the API runs as needs no DELETE on audit entries.
    /// It runs as its owner (the schema owner), deletes nothing newer than 30 days whatever it is passed, and nobody may run it until
    /// <c>deploy/db-roles.sql</c> says so. Only adds: the previous version keeps working against this schema.
    /// </summary>
    public partial class AuditPurgeFunction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The search path is fixed, with temporary objects last, so a caller cannot put its own table or operator in the way.
            // Any role may set its TimeZone, and ""30 days"" is counted in it: the floor is in hours, and the zone is fixed too.
            migrationBuilder.Sql(@"
CREATE FUNCTION public.purge_audit_entries(older_than timestamptz) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp SET timezone = 'UTC' AS $$
DECLARE
    removed integer;
BEGIN
    IF older_than IS NULL THEN
        RETURN 0;
    END IF;

    PERFORM set_config('auth.audit_purge', 'on', true);
    DELETE FROM public.audit_entries WHERE occurred_at < LEAST(older_than, now() - interval '720 hours');
    GET DIAGNOSTICS removed = ROW_COUNT;
    PERFORM set_config('auth.audit_purge', 'off', true);
    RETURN removed;
END
$$;
REVOKE ALL ON FUNCTION public.purge_audit_entries(timestamptz) FROM PUBLIC;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.purge_audit_entries(timestamptz);");
        }
    }
}
