#!/usr/bin/env bash
# Reference backup of one vereinsmeier installation, in the order that keeps rows and files consistent:
#   1. database (one snapshot; the manifest of counts and checksums is taken from the same snapshot)
#   2. file storage (receipts, documents, photos, data protection keys), after the database
#   3. Keycloak database (optional)
# The application does not have to be stopped. Configuration and secrets are not part of it: they come from your secret store.
#
#   PGURL='postgresql://owner@host/vereinsmeier' STORAGE_DIR=/data/storage [KC_PGURL='postgresql://keycloak@host/keycloak'] \
#     backup.sh /backups/2026-12-12
#
# PGURL needs an account that can read all tables (the owner, or a member of pg_read_all_data), not vm_app.
# Passwords belong in ~/.pgpass or PGPASSFILE, not in the URL. The output directory must be new or empty and is created
# with mode 700; encrypt it before it leaves the machine.
set -euo pipefail
out=${1:?output directory}
: "${PGURL:?PGURL}" "${STORAGE_DIR:?STORAGE_DIR}"
[ -d "$STORAGE_DIR" ] || { echo "STORAGE_DIR is not a directory" >&2; exit 2; }
umask 077
mkdir -p "$out"
[ -z "$(ls -A "$out")" ] || { echo "$out is not empty" >&2; exit 2; }
export PGOPTIONS='-c timezone=UTC -c datestyle=ISO,MDY -c extra_float_digits=1 -c intervalstyle=postgres'

# 1. database: an exported snapshot lets pg_dump and the manifest see exactly the same state
coproc SQL { psql "$PGURL" -qtAX -v ON_ERROR_STOP=1 -F $'\t'; }
trap 'kill "$SQL_PID" 2>/dev/null || true' EXIT
echo "begin isolation level repeatable read read only; select pg_export_snapshot();" >&"${SQL[1]}"
read -r snapshot <&"${SQL[0]}"
pg_dump --format=custom --no-owner --no-privileges --snapshot="$snapshot" --file="$out/db.dump" "$PGURL"
tables=$(psql "$PGURL" -qtAX -c "select table_name from information_schema.tables where table_schema = 'public' and table_type = 'BASE TABLE' order by 1")
: >"$out/manifest.tsv"
for t in $tables; do
  echo "select 'table', '$t', count(*), md5(coalesce(string_agg(x::text, E'\n' order by x::text), '')) from \"$t\" x;" >&"${SQL[1]}"
  read -r line <&"${SQL[0]}"
  printf '%s\n' "$line" >>"$out/manifest.tsv"
done
echo "select 'audit_tip', id, hash from audit_entries order by id desc limit 1;" >&"${SQL[1]}"
read -r line <&"${SQL[0]}" || true
printf '%s\n' "$line" >>"$out/manifest.tsv"
echo "commit;" >&"${SQL[1]}"; echo '\q' >&"${SQL[1]}"
wait "$SQL_PID" || true; trap - EXIT

# 2. files, after the database: a row of the dump never points to a file that is not in the archive yet
( cd "$STORAGE_DIR" && find . -path ./archive-work -prune -o -type f -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum | sed 's#  \./#\t#; s#^#file\t#' ) >>"$out/manifest.tsv"
tar -C "$STORAGE_DIR" --exclude=./archive-work -czf "$out/storage.tar.gz" .

# 3. Keycloak, its own database
if [ -n "${KC_PGURL:-}" ]; then pg_dump --format=custom --no-owner --no-privileges --file="$out/keycloak.dump" "$KC_PGURL"; fi

( cd "$out" && sha256sum -- * >SHA256SUMS )
echo "backup written to $out"
