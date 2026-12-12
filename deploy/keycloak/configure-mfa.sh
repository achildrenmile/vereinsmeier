#!/bin/sh
# Enforces TOTP for privileged roles in a Keycloak realm (Keycloak 26).
#
# - Realm role "mfa-pflicht" becomes a composite of the privileged roles.
# - Browser flow "browser-mfa" (copy of "browser"):
#     * OTP is REQUIRED for users with role mfa-pflicht (setup is forced at first login),
#     * other users get OTP only if they configured it (as before).
# - The realm's browser flow is switched to "browser-mfa".
#
# Usage: KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token> ./configure-mfa.sh
# Idempotent enough to re-run: existing objects are left alone.
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_TOKEN:?}"
ROLES="${MFA_ROLES:-praesident vizepraesident kassier rechnungspruefer admin}"
FLOW=browser-mfa
A="$KC_URL/admin/realms/$KC_REALM"
api() { m=$1; p=$2; shift 2; curl -fsS -X "$m" -H "Authorization: Bearer $KC_TOKEN" -H "Content-Type: application/json" "$A$p" "$@"; }
urlenc() { printf %s "$1" | sed 's/ /%20/g'; }
# Executions are listed and updated through the top-level flow (nested aliases give 404 on PUT).
setreq() { api PUT "/authentication/flows/$FLOW/executions" -d "{\"id\":\"$1\",\"requirement\":\"$2\"}"; }
exec_id() { api GET "/authentication/flows/$(urlenc "$1")/executions" | python3 -c "
import sys,json
for e in json.load(sys.stdin):
    if e.get('displayName')==sys.argv[1] and e.get('level')==int(sys.argv[2]): print(e['id']); break" "$2" "$3"; }

# 1. Role mfa-pflicht as composite of the privileged roles
api GET "/roles/mfa-pflicht" >/dev/null 2>&1 || api POST "/roles" -d '{"name":"mfa-pflicht","description":"Zweiter Faktor Pflicht (TOTP)"}'
MFA=$(api GET "/roles/mfa-pflicht")
for r in $ROLES; do api POST "/roles/$r/composites" -d "[$MFA]"; done

# 2. Flow copy
if ! api GET "/authentication/flows" | grep -q "\"alias\":\"$FLOW\""; then
  api POST "/authentication/flows/browser/copy" -d "{\"newName\":\"$FLOW\"}"
  FORMS="$FLOW forms"
  # Realms created with Keycloak 26.3 or later call the subflow "Conditional 2FA", older ones "Conditional OTP".
  COND="$FLOW Browser - Conditional 2FA"
  [ -n "$(exec_id "$FLOW" "$COND" 1)" ] || COND="$FLOW Browser - Conditional OTP"
  # 2a. Existing conditional OTP: only for users WITHOUT mfa-pflicht (avoids a double prompt)
  api POST "/authentication/flows/$(urlenc "$COND")/executions/execution" -d '{"provider":"conditional-user-role"}'
  E=$(exec_id "$FLOW" "Condition - user role" 2)
  setreq "$E" REQUIRED
  api POST "/authentication/executions/$E/config" -d '{"alias":"not-mfa-pflicht","config":{"condUserRole":"mfa-pflicht","negate":"true"}}'
  # 2b. New conditional subflow: mfa-pflicht -> OTP form required
  api POST "/authentication/flows/$(urlenc "$FORMS")/executions/flow" -d '{"alias":"MFA by role","type":"basic-flow","provider":"registration-page-form"}'
  S=$(exec_id "$FLOW" "MFA by role" 1)
  setreq "$S" CONDITIONAL
  # New executions land first; move the subflow after the password form and the conditional OTP.
  api POST "/authentication/executions/$S/lower-priority"
  api POST "/authentication/executions/$S/lower-priority"
  api POST "/authentication/flows/MFA%20by%20role/executions/execution" -d '{"provider":"conditional-user-role"}'
  api POST "/authentication/flows/MFA%20by%20role/executions/execution" -d '{"provider":"auth-otp-form"}'
  C=$(exec_id "MFA by role" "Condition - user role" 0)
  O=$(exec_id "MFA by role" "OTP Form" 0)
  setreq "$C" REQUIRED
  setreq "$O" REQUIRED
  api POST "/authentication/executions/$C/config" -d '{"alias":"is-mfa-pflicht","config":{"condUserRole":"mfa-pflicht","negate":"false"}}'
fi

# 3. Bind
api PUT "" -d "{\"browserFlow\":\"$FLOW\"}"
echo "MFA flow active in realm $KC_REALM for roles: $ROLES"
