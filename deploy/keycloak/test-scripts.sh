#!/bin/sh
# Runs the realm scripts against a throw-away Keycloak that was started with deploy/dev/realm-musterverein.json
# (CI job "keycloak-scripts", or locally against the dev stack): configure-mfa.sh, configure-reset.sh, configure-level.sh,
# then check-realm.sh must pass, and it must fail for a realm that was changed on purpose. Changes the realm it is given.
#
# Usage: KC_URL=http://localhost:8180 KC_REALM=musterverein KC_ADMIN_USER=admin KC_ADMIN_PASSWORD=... deploy/keycloak/test-scripts.sh
# Invented dev data only. Never run it against a realm that is in use.
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_ADMIN_USER:?}" "${KC_ADMIN_PASSWORD:?}"
D=$(cd "$(dirname "$0")" && pwd)
export KC_URL KC_REALM
# A fresh token for every step: the admin token of the master realm lives only a minute.
token() {
  curl -fsS -d client_id=admin-cli -d grant_type=password --data-urlencode "username=$KC_ADMIN_USER" --data-urlencode "password=$KC_ADMIN_PASSWORD" \
    "$KC_URL/realms/master/protocol/openid-connect/token" | python3 -c 'import sys,json; print(json.load(sys.stdin)["access_token"])'
}
step() { echo "== $*"; }
run() { script=$1; shift; KC_TOKEN=$(token) "$@" "$D/$script"; }

step "check-realm.sh must fail for the plain dev realm (no second factor, no reset flow, no level)"
rc=0; KC_TOKEN=$(token) REQUIRE_LEVEL=1 "$D/check-realm.sh" >/dev/null || rc=$?
[ "$rc" -eq 1 ] || { echo "expected exit code 1 from check-realm.sh on the unconfigured realm, got $rc"; exit 1; }

step "configure-mfa.sh"; run configure-mfa.sh env
step "configure-reset.sh"; run configure-reset.sh env
step "configure-level.sh"; run configure-level.sh env
step "the scripts can be run again without changes"
run configure-mfa.sh env; run configure-reset.sh env; run configure-level.sh env

# The dev realm has no password policy; the baseline asks for one, and the operator sets it (README, "Realm baseline").
step "password policy of the baseline"
KC_TOKEN=$(token)
curl -fsS -X PUT -H "Authorization: Bearer $KC_TOKEN" -H "Content-Type: application/json" -d '{"passwordPolicy":"length(12) and notUsername"}' "$KC_URL/admin/realms/$KC_REALM" >/dev/null

step "check-realm.sh must pass on the configured realm"
KC_TOKEN=$(token) REQUIRE_LEVEL=1 "$D/check-realm.sh"

step "check-realm.sh must fail for a realm that was weakened on purpose (access token valid for 10 hours)"
KC_TOKEN=$(token); export KC_TOKEN
curl -fsS -X PUT -H "Authorization: Bearer $KC_TOKEN" -H "Content-Type: application/json" -d '{"accessTokenLifespan":36000}' "$KC_URL/admin/realms/$KC_REALM" >/dev/null
rc=0; "$D/check-realm.sh" >/dev/null || rc=$?
[ "$rc" -eq 1 ] || { echo "expected exit code 1 from check-realm.sh on the weakened realm, got $rc"; exit 1; }
echo "all realm script checks passed"
