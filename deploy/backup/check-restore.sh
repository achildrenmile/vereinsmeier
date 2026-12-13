#!/usr/bin/env bash
# Restores a backup into a throw-away PostgreSQL container and checks it: the dump restores completely, the audit chain
# is intact, every file a row points to is in the storage archive (receipts also with the same hash), the data
# protection keys are there, and (with --manifest) the contents equal what the backup script recorded.
#
#   check-restore.sh --dump db.dump --storage storage.tar.gz [--manifest manifest.tsv] [--image postgres:17-alpine] [--smoke-api IMAGE]
#
# It only talks to a container it creates itself (no published port, removed at the end, also after Ctrl-C), refuses a
# target that is not empty, and prints counts and row ids only: no names, no file names, no mail addresses.
# With --smoke-api the API image (the one that runs in operation) is started on the restored copy, without any mail
# sending, and must answer /healthz; afterwards the audit chain is checked again and no mail may have been sent.
# Exit code 0: all checks passed. 1: a check failed. 2: wrong usage or the check could not run.
set -u -o pipefail

dump= storage= manifest= image=postgres:17-alpine verbose=0 allow_empty=0 smoke=
usage() { sed -n '2,11p' "$0" | sed 's/^# \{0,1\}//'; echo "  --verbose  also print the error output of pg_restore (may contain personal data)"; echo "  --allow-empty  accept a dump without audit entries"; }
while [ $# -gt 0 ]; do
  case $1 in
    --dump) dump=${2:-}; shift 2 ;;
    --storage) storage=${2:-}; shift 2 ;;
    --manifest) manifest=${2:-}; shift 2 ;;
    --image) image=${2:-}; shift 2 ;;
    --smoke-api) smoke=${2:-}; shift 2 ;;
    --verbose) verbose=1; shift ;;
    --allow-empty) allow_empty=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done
[ -n "$dump" ] && [ -n "$storage" ] || { usage >&2; exit 2; }
for f in "$dump" "$storage" ${manifest:+"$manifest"}; do [ -f "$f" ] && [ -r "$f" ] || { echo "not a readable file: $f" >&2; exit 2; }; done
command -v docker >/dev/null || { echo "docker is needed" >&2; exit 2; }

failures=0 passed=0
pass() { printf 'PASS  %s\n' "$*"; passed=$((passed + 1)); }
fail() { printf 'FAIL  %s\n' "$*"; failures=$((failures + 1)); }
info() { printf 'INFO  %s\n' "$*"; }

work=$(mktemp -d) || exit 2
chmod 700 "$work"
name=vm-restore-check-$$-$RANDOM
cleanup() { docker rm -fv "$name" "$name-api" >/dev/null 2>&1; rm -rf "$work"; }
trap cleanup EXIT
trap 'printf "FAIL  interrupted\n"; exit 130' INT TERM

q() { docker exec "$name" psql -U postgres -d restorecheck -qtAX -v ON_ERROR_STOP=1 "$@"; }

# --- 1. the dump is a PostgreSQL custom-format archive and the storage archive can be read -----------------------------
[ "$(head -c 5 "$dump")" = PGDMP ] && pass "dump has the custom format header" || { fail "dump is not a pg_dump custom-format file"; echo "RESULT FAIL ($failures check failed)"; exit 1; }
if tar -tf "$storage" >"$work/list" 2>/dev/null; then
  if tar -tvf "$storage" 2>/dev/null | grep -q '^[lh]'; then fail "storage archive contains links"; else pass "storage archive is readable ($(wc -l <"$work/list") entries, no links)"; fi
else
  fail "storage archive cannot be read (truncated or not a tar file)"
fi

# --- 2. throw-away database ------------------------------------------------------------------------------------------
pgpass=$(head -c 18 /dev/urandom | base64 | tr -dc A-Za-z0-9)
docker run -d --name "$name" --label vereinsmeier.restore-check=1 --memory 1g -e POSTGRES_PASSWORD="$pgpass" \
  -e POSTGRES_DB=restorecheck "$image" >/dev/null 2>"$work/run.err" || { echo "FAIL  could not start the PostgreSQL container ($image)"; echo "RESULT FAIL"; exit 2; }
for _ in $(seq 1 90); do docker exec "$name" psql -h 127.0.0.1 -U postgres -d restorecheck -qtAX -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
q -c 'select 1' >/dev/null 2>&1 || { echo "FAIL  the PostgreSQL container did not become ready"; echo "RESULT FAIL"; exit 2; }
objects=$(q -c "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname not in ('pg_catalog','information_schema','pg_toast') and c.relkind in ('r','v','m','S','p')")
if [ "$objects" != 0 ]; then fail "target database is not empty ($objects objects): refusing to restore"; echo "RESULT FAIL"; exit 1; fi
pass "target database is empty and belongs to this run"

# --- 3. restore ------------------------------------------------------------------------------------------------------
docker cp "$dump" "$name:/tmp/db.dump" >/dev/null || { echo "FAIL  could not copy the dump"; echo "RESULT FAIL"; exit 2; }
if docker exec "$name" pg_restore --exit-on-error --no-owner --no-privileges -U postgres -d restorecheck /tmp/db.dump 2>"$work/restore.err"; then
  pass "pg_restore finished without errors"
else
  fail "pg_restore failed (truncated or damaged dump?)"
  [ "$verbose" = 1 ] && sed 's/^/      /' "$work/restore.err"
  echo "RESULT FAIL ($failures checks failed)"; exit 1
fi

# --- 4. tables, counts, checksums ------------------------------------------------------------------------------------
tables=$(q -c "select table_name from information_schema.tables where table_schema = 'public' and table_type = 'BASE TABLE' order by 1")
[ -n "$tables" ] || { fail "the dump contains no tables"; echo "RESULT FAIL"; exit 1; }
for t in audit_entries members "__EFMigrationsHistory"; do grep -qx -- "$t" <<<"$tables" || fail "table $t is missing"; done
: >"$work/tables.tsv"
summary=
while IFS= read -r t; do
  row=$(q -F $'\t' -c "select count(*), md5(coalesce(string_agg(x::text, E'\\n' order by x::text), '')) from \"$t\" x") || row="?	?"
  printf '%s\t%s\n' "$t" "$row" >>"$work/tables.tsv"
  summary="$summary $t=${row%%$'\t'*}"
done <<<"$tables"
pass "$(wc -l <"$work/tables.tsv") tables restored"
info "rows:$summary"
info "migrations: $(q -c 'select count(*) from "__EFMigrationsHistory"'), latest $(q -c 'select max(migration_id) from "__EFMigrationsHistory"')"

# --- 5. audit chain (the same rule as GET /api/audit/verify, computed in SQL) -----------------------------------------
entries=$(q -c 'select count(*) from audit_entries')
audit_broken() { q -c "select coalesce(min(id)::text, '') from (
      select id, previous_hash, hash, lag(hash) over (order by id) as before,
             upper(encode(sha256(convert_to(previous_hash || '|' || trunc(extract(epoch from \"at\") * 10000000 + 621355968000000000)::text || '|' || actor || '|' || entity || '|' ||
               entity_id::text || '|' || action || '|' || changes, 'UTF8')), 'hex')) as recomputed
      from audit_entries) c
    where previous_hash is distinct from coalesce(before, '') or hash is distinct from recomputed"; }
if [ "$entries" = 0 ] && [ "$allow_empty" = 0 ]; then fail "audit log is empty (empty dump or wrong database?)"; else
  broken=$(audit_broken)
  [ -z "$broken" ] && pass "audit chain intact ($entries entries)" || fail "audit chain broken at entry $broken"
fi

# --- 6. files --------------------------------------------------------------------------------------------------------
mkdir "$work/storage"
if tar -xf "$storage" -C "$work/storage" --no-same-owner --no-same-permissions 2>/dev/null; then
  keys=$(find "$work/storage/keys" -maxdepth 1 -name '*.xml' -type f 2>/dev/null | wc -l)
  valid=0; for k in "$work/storage/keys"/*.xml; do [ -f "$k" ] && grep -q '<key ' "$k" && grep -q '<descriptor' "$k" && valid=$((valid + 1)); done
  if [ "$keys" -ge 1 ] && [ "$valid" -eq "$keys" ]; then pass "data protection keys present ($keys)"; else fail "data protection keys missing or unreadable (found $keys, valid $valid)"; fi

  q -F $'\t' -c "
    select 'receipts.storage_key', id, storage_key, sha256 from receipts where storage_key <> ''
    union all select 'membership_applications.proof_storage_key', id, proof_storage_key, '' from membership_applications where proof_storage_key is not null
    union all select 'inventory_items.photo_key', id, photo_key, '' from inventory_items where photo_key is not null
    union all select 'inventory_items.thumbnail_key', id, thumbnail_key, '' from inventory_items where thumbnail_key is not null
    union all select 'processors.agreement_file_key', id, agreement_file_key, '' from processors where agreement_file_key is not null" >"$work/refs.tsv"
  refs=0 missing=0 badhash=0
  : >"$work/missing.txt"; : >"$work/referenced.txt"
  while IFS=$'\t' read -r col id key sha; do
    refs=$((refs + 1)); printf '%s\n' "$key" >>"$work/referenced.txt"
    case $key in /*|*..*) missing=$((missing + 1)); echo "$col $id (unsafe key)" >>"$work/missing.txt"; continue ;; esac
    if [ ! -f "$work/storage/$key" ]; then missing=$((missing + 1)); echo "$col $id" >>"$work/missing.txt"; continue; fi
    if [ -n "$sha" ] && [ "$(sha256sum "$work/storage/$key" | cut -d' ' -f1)" != "$sha" ]; then badhash=$((badhash + 1)); echo "$col $id (hash differs)" >>"$work/missing.txt"; fi
  done <"$work/refs.tsv"
  if [ "$missing" -eq 0 ] && [ "$badhash" -eq 0 ]; then pass "all $refs file references have their file (receipts: same hash)"
  else fail "$missing of $refs file references have no file, $badhash receipts have another hash"; head -5 "$work/missing.txt" | sed 's/^/      /'; fi
  orphans=$( (cd "$work/storage" && find . -type f -not -path './keys/*' | sed 's#^\./##' | sort) | comm -23 - <(sort "$work/referenced.txt") | wc -l)
  info "files in the archive that no row points to: $orphans (written after the dump, or removed rows; not an error)"
else
  fail "storage archive could not be extracted"
fi

# --- 7. manifest of the backup script (optional) ---------------------------------------------------------------------
if [ -n "$manifest" ]; then
  diffs=$(awk -F'\t' 'NR==FNR { if ($1 == "table") want[$2] = $3 "\t" $4; next } { have[$1] = $2 "\t" $3 } END { n = 0; for (t in want) if (have[t] != want[t]) { print t; n++ } for (t in have) if (!(t in want)) print t " (not in the manifest)" }' "$manifest" "$work/tables.tsv")
  wanted=$(awk -F'\t' '$1 == "table"' "$manifest" | wc -l)
  if [ "$wanted" -eq 0 ]; then fail "manifest has no table lines"; elif [ -z "$diffs" ]; then pass "row counts and checksums of all $wanted tables equal the manifest"; else fail "tables differ from the manifest:"; echo "$diffs" | sed 's/^/      /'; fi
  tip_want=$(awk -F'\t' '$1 == "audit_tip" { print $2 "\t" $3 }' "$manifest")
  tip_have=$(q -F $'\t' -c 'select id, hash from audit_entries order by id desc limit 1')
  [ -n "$tip_want" ] && [ "$tip_want" = "$tip_have" ] && pass "last audit entry equals the manifest" || fail "last audit entry differs from the manifest (entries removed at the end?)"
  fm=0 ff=0 fc=0
  while IFS=$'\t' read -r kind sha path; do
    [ "$kind" = file ] || continue
    fc=$((fc + 1))
    if [ ! -f "$work/storage/$path" ]; then fm=$((fm + 1)); elif [ "$(sha256sum "$work/storage/$path" | cut -d' ' -f1)" != "$sha" ]; then ff=$((ff + 1)); fi
  done <"$manifest"
  [ "$fm" -eq 0 ] && [ "$ff" -eq 0 ] && pass "all $fc files of the manifest are in the archive with the same hash" || fail "of $fc files in the manifest $fm are missing and $ff have another hash"
fi

# --- 8. the API on the restored copy (optional) -----------------------------------------------------------------------
if [ -n "$smoke" ]; then
  mails_before=$(q -c 'select (select count(*) from sent_mails) || $$/$$ || (select count(*) from outbox_mails where status <> $$Queued$$)')
  chmod -R a+rwX "$work/storage"
  # The API shares the network of the database container (no published port, nothing else reachable), runs as in operation
  # (read-only, no root) and has no mail server and no receipt mailbox: nothing can be sent.
  if docker run -d --name "$name-api" --network "container:$name" --read-only --tmpfs /tmp --memory 1g -v "$work/storage:/data" \
      -e VM_ROLE=api -e ASPNETCORE_URLS=http://127.0.0.1:8080 -e Storage__Root=/data -e Db__MigrateOnStart=true \
      -e "ConnectionStrings__Db=Host=127.0.0.1;Database=restorecheck;Username=postgres;Password=$pgpass" \
      -e Auth__Authority=http://127.0.0.1:1/realms/none -e Auth__RequireHttpsMetadata=false \
      -e Mail__SmtpHost= -e Mail__ReceiptImapHost= "$smoke" >/dev/null 2>"$work/api.err"; then
    up=0
    for _ in $(seq 1 60); do
      [ "$(docker exec "$name" wget -qO- http://127.0.0.1:8080/healthz 2>/dev/null)" = '"ok"' ] && { up=1; break; }
      [ "$(docker inspect -f '{{.State.Running}}' "$name-api" 2>/dev/null)" = true ] || break
      sleep 2
    done
    if [ "$up" = 1 ]; then
      pass "API started on the restored copy without mail sending and answers /healthz"
      [ "$entries" = 0 ] || { broken=$(audit_broken); [ -z "$broken" ] && pass "audit chain still intact after the API start" || fail "audit chain broken at entry $broken after the API start"; }
      [ "$(q -c 'select (select count(*) from sent_mails) || $$/$$ || (select count(*) from outbox_mails where status <> $$Queued$$)')" = "$mails_before" ] \
        && pass "no mail was sent by the API on the restored copy" || fail "mails were sent or changed by the API on the restored copy"
    else
      fail "API did not become healthy on the restored copy (see: docker logs; the container is removed at the end)"
      [ "$verbose" = 1 ] && docker logs "$name-api" 2>&1 | tail -n 20 | sed 's/^/      /'
    fi
  else
    fail "could not start the API image ($smoke)"
  fi
fi

if [ "$failures" -eq 0 ]; then echo "RESULT PASS ($passed checks)"; exit 0; fi
echo "RESULT FAIL ($failures of $((passed + failures)) checks failed)"; exit 1
