#!/bin/bash
# Backs up the database, uploaded files and sign-in keys into ./backups and keeps 14 days.
# Run from the project folder on the server:  ./deploy/backup.sh
# Daily at 02:00:  crontab -e  then add  0 2 * * * cd /opt/safelearnkids && ./deploy/backup.sh >> backups/backup.log 2>&1
set -euo pipefail
# Backups hold the sign-in keys and every family's data: readable by this user only (BUG-073).
umask 077
cd "$(dirname "$0")/.."
# A value from .env without a Windows line ending or surrounding quotes (BUG-088).
env_value() { grep -E "^$1=" .env | tail -n1 | cut -d= -f2- | tr -d '\r' | sed -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'$/\1/"; }
MSSQL_SA_PASSWORD=$(env_value MSSQL_SA_PASSWORD)
stamp=$(date +%F-%H%M)
# The compose project name is fixed in docker-compose.yml ("name:"), so it is known even when the stack is stopped.
project=$(docker compose config --format json 2>/dev/null | grep -o '"name": *"[^"]*"' | head -n1 | sed 's/.*"\([^"]*\)"$/\1/')
project=${project:-safelearnkids}
mkdir -p backups
chmod 700 backups

echo "[$stamp] database"
# The password goes in the environment of the command inside the container, never on a command line (BUG-088).
trap 'docker compose exec -T db rm -f "/var/opt/mssql/backup-$stamp.bak" >/dev/null 2>&1 || true' EXIT
docker compose exec -T -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" db /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b \
    -Q "BACKUP DATABASE [hoctapchotre] TO DISK = N'/var/opt/mssql/backup-$stamp.bak' WITH INIT, CHECKSUM"
docker compose cp "db:/var/opt/mssql/backup-$stamp.bak" "backups/hoctapchotre-$stamp.bak"

echo "[$stamp] uploads and keys"
# The archive comes out through this shell, so the file belongs to this user and is private from its first byte (QA-22).
docker run --rm -v "${project}_uploads:/data:ro" alpine tar czf - -C /data . > "backups/uploads-$stamp.tgz"
docker run --rm -v "${project}_appdata:/data:ro" alpine tar czf - -C /data . > "backups/appdata-$stamp.tgz"

# With BACKUP_PASSPHRASE in .env each file is encrypted (gpg AES-256) and the plain copy removed.
BACKUP_PASSPHRASE=$(env_value BACKUP_PASSPHRASE || true)
if [ -n "$BACKUP_PASSPHRASE" ]; then
    for file in "backups/hoctapchotre-$stamp.bak" "backups/uploads-$stamp.tgz" "backups/appdata-$stamp.tgz"; do
        gpg --batch --yes --pinentry-mode loopback --passphrase-fd 0 --symmetric --cipher-algo AES256 -o "$file.gpg" "$file" <<< "$BACKUP_PASSPHRASE"
        rm -f "$file"
    done
else
    echo "[$stamp] warning: BACKUP_PASSPHRASE is not set, backups are not encrypted"
fi
chmod 600 backups/*-"$stamp".*

find backups -type f \( -name '*.bak' -o -name '*.tgz' -o -name '*.gpg' \) -mtime +14 -delete
echo "[$stamp] done"
