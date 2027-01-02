#!/bin/bash
# Prepares the SafeLearn Kids database inside docker compose (service "db-init"); safe to run on every start.
#  1. creates the database and its schema the first time only (database/01-schema.sql),
#  2. adds missing reference data (database/02-reference-data.sql),
#  3. creates or updates the app's own SQL login "safelearn_app" (db_owner of this database only; the app adds
#     later columns at startup, so it needs ALTER rights).
set -euo pipefail

# The defaults are the compose setup; the overrides exist only to try the script against a local SQL Server.
# Passwords never go on a command line, where every process can read them (QA-22): sqlcmd takes SQLCMDPASSWORD from the
# environment, and the statement with the app's password comes from a private file.
umask 077
SQLCMD=${SQLCMD:-/opt/mssql-tools18/bin/sqlcmd}
SQL_SERVER=${SQL_SERVER:-db}
DB=${DB_NAME:-hoctapchotre}
if [ "${SQL_WINDOWS_AUTH:-0}" = "1" ]; then AUTH=(-E); else : "${MSSQL_SA_PASSWORD:?MSSQL_SA_PASSWORD is not set}"; AUTH=(-U sa); export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"; fi
run() { "$SQLCMD" -S "$SQL_SERVER" "${AUTH[@]}" -C -b -I -f 65001 "$@"; }

: "${APP_DB_PASSWORD:?APP_DB_PASSWORD is not set}"
case "$APP_DB_PASSWORD" in *"'"*|*";"*) echo "APP_DB_PASSWORD must not contain ' or ;" >&2; exit 1;; esac

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

for _ in $(seq 1 60); do
    run -Q "SELECT 1" -o /dev/null 2>/dev/null && break
    echo "waiting for SQL Server..."; sleep 2
done

run -Q "IF DB_ID(N'$DB') IS NULL CREATE DATABASE [$DB];"
has_schema=$(run -d "$DB" -h -1 -W -Q "SET NOCOUNT ON; SELECT CASE WHEN OBJECT_ID(N'dbo.Users') IS NULL THEN 0 ELSE 1 END;")
if [ "$has_schema" = "0" ]; then
    echo "Creating the schema..."
    # One transaction for the whole file (one sqlcmd session runs all three inputs): an error or an interrupted run
    # rolls everything back, so a half-made schema can never pass the dbo.Users check on the next start (BUG-074).
    printf 'SET XACT_ABORT ON;\nBEGIN TRANSACTION;\nGO\n' > "$work/begin.sql"
    printf 'GO\nIF @@TRANCOUNT > 0 COMMIT TRANSACTION;\nGO\n' > "$work/commit.sql"
    run -d "$DB" -i "$work/begin.sql,${SQL_DIR:-/database}/01-schema.sql,$work/commit.sql"
else
    echo "Schema already present, skipping 01-schema.sql."
fi
run -d "$DB" -i "${SQL_DIR:-/database}/02-reference-data.sql"

cat > "$work/login.sql" <<SQL
IF SUSER_ID(N'safelearn_app') IS NULL CREATE LOGIN [safelearn_app] WITH PASSWORD = N'$APP_DB_PASSWORD', CHECK_POLICY = ON;
ELSE ALTER LOGIN [safelearn_app] WITH PASSWORD = N'$APP_DB_PASSWORD';
SQL
run -x -i "$work/login.sql"
run -d "$DB" -Q "IF USER_ID(N'safelearn_app') IS NULL CREATE USER [safelearn_app] FOR LOGIN [safelearn_app];
                 IF IS_ROLEMEMBER(N'db_owner', N'safelearn_app') = 0 ALTER ROLE db_owner ADD MEMBER [safelearn_app];"
echo "Database ready."
