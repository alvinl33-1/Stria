-- 5.4b database split (PHASE_3_PLAN.md "5.4 design", lecture 14 §6). The migration job's role owns
-- every table and is the only one with DDL; the server's role keeps the DML its code uses, and
-- KillSwitchEvents is insert-only for it. "Converge": the existing demo (the server's role owns the
-- tables) and a fresh environment (the migrator created them) end in the same state, and a second
-- run changes nothing. Role names stay out of EF migrations: Compose and the tests have no such roles.
--
-- Run by the Entra admin in the application database, after the first migration:
--   psql "<connection>" -v app_role=id-stria-demo -v migrate_role=id-stria-migrate-demo -f infra/postgres/converge-roles.sql
-- Stria.Tests/DatabaseRolesTests.cs runs this same file with psql and checks the result with real logins.

-- Without this psql reports a failed statement and carries on; with it, the first error exits non-zero
-- and the open transaction rolls back. A missing -v variable is a syntax error, so it stops here too.
\set ON_ERROR_STOP on

BEGIN;

-- The new owner needs CREATE on the schema before anything can move to it.
GRANT USAGE, CREATE ON SCHEMA public TO :"migrate_role";
GRANT USAGE ON SCHEMA public TO :"app_role";

-- Moves everything the server's role owns in this database: tables, indexes, the identity sequence.
-- A no-op when the migrator created the tables.
REASSIGN OWNED BY :"app_role" TO :"migrate_role";

-- No DDL for the server. A privilege granted to PUBLIC reaches every role, and new Azure databases
-- may grant CREATE on public to PUBLIC, so revoking it from the role alone isn't enough.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
REVOKE CREATE ON SCHEMA public FROM :"app_role";

-- Tables the migrator creates later reach the server without another script. A new table the server
-- must not update or delete needs its own REVOKE below.
ALTER DEFAULT PRIVILEGES FOR ROLE :"migrate_role" IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"app_role";

GRANT SELECT, INSERT, UPDATE, DELETE ON "ChaosExperiments" TO :"app_role";
GRANT SELECT, INSERT ON "KillSwitchEvents" TO :"app_role";
-- No-ops unless default privileges predate a table, e.g. after the tables are recreated.
REVOKE UPDATE, DELETE, TRUNCATE ON "KillSwitchEvents" FROM :"app_role";
REVOKE ALL ON "__EFMigrationsHistory" FROM :"app_role";

COMMIT;
