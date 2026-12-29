-- The database role the API runs as (SEC-12). The migration job keeps the role that owns the schema; this one can only read and write
-- data, so the API cannot change tables, drop the triggers that protect the audit log, or edit or delete an audit entry.
--
-- The compose stack runs this after every migration (the db-roles service). It is safe to repeat, on an empty or an existing database.
-- By hand, connected as the role that owns the schema and may create roles:
--
--   APP_DB_PASSWORD=... psql "host=... dbname=auth user=..." -v ON_ERROR_STOP=1 -f db-roles.sql
\set ON_ERROR_STOP on
\getenv app_password APP_DB_PASSWORD
\set owner_password ''
\getenv owner_password PGPASSWORD

-- With the owner's password the API could simply log in as the owner, and the example value is public.
SELECT :'app_password' IN ('', 'change-me-too') OR :'app_password' = :'owner_password' AS unsafe \gset
\if :unsafe
DO $$ BEGIN RAISE EXCEPTION 'APP_DB_PASSWORD must be set to its own random value, different from the database owner''s password.'; END $$;
\endif

-- One transaction, so there is never a moment in which the role holds more than it should.
BEGIN;

SELECT 'CREATE ROLE auth_app' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'auth_app') \gexec
ALTER ROLE auth_app WITH LOGIN PASSWORD :'app_password';
ALTER ROLE auth_app RESET ALL;

-- PostgreSQL 15 and later do this already; a database carried over from an older version may not.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;

GRANT USAGE ON SCHEMA public TO auth_app;

REVOKE ALL ON ALL TABLES IN SCHEMA public FROM auth_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO auth_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO auth_app;

-- Audit entries are never edited, and the API cannot delete them itself. Old ones go through purge_audit_entries, which runs as the owner
-- and removes nothing newer than 30 days. The function exists once the migrations have run.
REVOKE UPDATE, DELETE ON audit_entries FROM auth_app;
-- The migration takes the function from PUBLIC, but a restore with --no-privileges gives it back, so it is taken away here as well.
SELECT 'REVOKE ALL ON FUNCTION public.purge_audit_entries(timestamptz) FROM PUBLIC'
    WHERE to_regprocedure('public.purge_audit_entries(timestamptz)') IS NOT NULL \gexec
SELECT 'GRANT EXECUTE ON FUNCTION public.purge_audit_entries(timestamptz) TO auth_app'
    WHERE to_regprocedure('public.purge_audit_entries(timestamptz)') IS NOT NULL \gexec

-- The readiness check reads which migrations ran. Only the migration job records them.
REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM auth_app;

-- Tables a later migration creates, so the API can use them as soon as they exist.
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO auth_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO auth_app;

COMMIT;
