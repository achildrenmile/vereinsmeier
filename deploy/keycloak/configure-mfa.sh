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
#
# Safe to run again, also after an abort: the flow is bound to the realm only after it was checked completely.
# An incomplete flow that is not in use is deleted and built again. An incomplete flow that is in use is never
# touched: the script stops with exit code 1 before it changes anything. A correct realm stays unchanged.
# If the realm uses "browser-mfa-level" (a checked copy, see configure-level.sh), that flow stays bound.
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_TOKEN:?}"
ROLES="${MFA_ROLES:-praesident vizepraesident kassier rechnungspruefer admin}"
FLOW=browser-mfa
A="$KC_URL/admin/realms/$KC_REALM"
api() { m=$1; p=$2; shift 2; curl -fsS -X "$m" -H "Authorization: Bearer $KC_TOKEN" -H "Content-Type: application/json" "$A$p" "$@"; }
fail() { echo "configure-mfa: $*" >&2; exit 1; }
urlenc() { printf %s "$1" | sed 's/ /%20/g'; }
# Executions are listed and updated through the top-level flow (nested aliases give 404 on PUT).
setreq() { api PUT "/authentication/flows/$FLOW/executions" -d "{\"id\":\"$1\",\"requirement\":\"$2\"}"; }
# find_exec <flow> <display name> <level>: id of the execution, empty if there is none
find_exec() {
  list=$(api GET "/authentication/flows/$(urlenc "$1")/executions") || return 1
  printf %s "$list" | python3 -c "
import sys,json
for e in json.load(sys.stdin):
    if e.get('displayName')==sys.argv[1] and e.get('level')==int(sys.argv[2]): print(e['id']); break" "$2" "$3"; }
exec_id() {
  found=$(find_exec "$@") || return 1
  [ -n "$found" ] || { echo "configure-mfa: '$2' not found in flow '$1'" >&2; return 1; }
  echo "$found"; }
flow_id() {
  list=$(api GET "/authentication/flows") || return 1
  printf %s "$list" | python3 -c "
import sys,json
for f in json.load(sys.stdin):
    if f['alias']==sys.argv[1]: print(f['id'])" "$FLOW"; }
# Where the flow with the given id is in use: realm bindings and overrides of single clients.
flow_usage() {
  realm=$(api GET "") || return 1
  clients=$(api GET "/clients") || return 1
  printf '[%s,%s]' "$realm" "$clients" | python3 -c "
import sys,json
realm,clients=json.load(sys.stdin)
alias,id=sys.argv[1:]
for k,v in realm.items():
    if k.endswith('Flow') and v==alias: print('realm setting '+k)
for c in clients:
    if id in (c.get('authenticationFlowBindingOverrides') or {}).values(): print('client '+c['clientId'])" "$FLOW" "$1"; }
# Prints what is wrong with the flow; no output means that TOTP is enforced.
flow_problems() {
  list=$(api GET "/authentication/flows/$FLOW/executions") || return 1
  # The settings of the role conditions are separate objects: collect them as {"<id>": {...}, ...}.
  configs='"":{}'
  for c in $(printf %s "$list" | python3 -c "
import sys,json
for e in json.load(sys.stdin):
    if e.get('providerId')=='conditional-user-role' and e.get('authenticationConfig'): print(e['authenticationConfig'])"); do
    config=$(api GET "/authentication/config/$c") || return 1
    configs="$configs,\"$c\":$config"
  done
  printf '[%s,{%s}]' "$list" "$configs" | python3 -c "
import sys,json
rows,configs=json.load(sys.stdin)
flow=sys.argv[1]
root={'name':flow,'children':[]}; path=[root]
for e in rows:
    node={'name':e.get('displayName'),'provider':e.get('providerId'),'req':e.get('requirement'),
          'config':configs.get(e.get('authenticationConfig') or '',{}).get('config',{}),'children':[]}
    del path[e['level']+1:]
    path[-1]['children'].append(node); path.append(node)
def child(node,**want):
    return next((c for c in node['children'] if all(c[k]==v for k,v in want.items())),None)
def condition(node,negate):
    return any(c['provider']=='conditional-user-role' and c['req']=='REQUIRED' and c['config'].get('condUserRole')=='mfa-pflicht'
               and (c['config'].get('negate')=='true')==negate for c in node['children'])
out=[]
forms=child(root,name=flow+' forms')
if not forms or forms['req'] not in ('ALTERNATIVE','REQUIRED'): out.append('the subflow with the login forms is missing or disabled'); forms={'children':[]}
password=child(forms,provider='auth-username-password-form',req='REQUIRED')
if not password: out.append('the password form is missing or not REQUIRED')
mfa=child(forms,name='MFA by role')
if not mfa: out.append('the subflow \"MFA by role\" is missing')
else:
    if mfa['req']!='CONDITIONAL': out.append('the subflow \"MFA by role\" is not CONDITIONAL')
    if password and forms['children'].index(mfa)<forms['children'].index(password): out.append('the subflow \"MFA by role\" comes before the password form')
    if not condition(mfa,False): out.append('\"MFA by role\" has no REQUIRED condition for the role mfa-pflicht')
    if sum(c['provider'].startswith('conditional-') for c in mfa['children'] if c['provider'])!=1: out.append('\"MFA by role\" must have exactly one condition')
    if not child(mfa,provider='auth-otp-form',req='REQUIRED'): out.append('the OTP form in \"MFA by role\" is missing or not REQUIRED')
optional=next((c for c in forms['children'] if c['name'] in (flow+' Browser - Conditional 2FA',flow+' Browser - Conditional OTP')),None)
if optional and optional['req']!='DISABLED' and not condition(optional,True): out.append('the optional OTP subflow does not exclude the role mfa-pflicht')
print('; '.join(out))" "$FLOW"; }

# 1. Look at an existing flow first: nothing has been changed when the script stops here.
ID=$(flow_id)
USED=
if [ -n "$ID" ]; then
  USED=$(flow_usage "$ID")
  PROBLEMS=$(flow_problems)
  if [ -n "$PROBLEMS" ] && [ -n "$USED" ]; then
    fail "the flow '$FLOW' is in use ($(echo "$USED" | paste -sd, -)) but incomplete: $PROBLEMS.
TOTP may NOT be enforced at the moment. Nothing was changed. Bind the flow 'browser' instead
(Authentication -> browser -> Action -> Bind flow), remove the overrides of clients, then run this script again."
  fi
  if [ -n "$PROBLEMS" ]; then
    echo "Flow '$FLOW' is incomplete and not in use, building it again ($PROBLEMS)"
    api DELETE "/authentication/flows/$ID"
    ID=
  fi
fi

# 2. Role mfa-pflicht as composite of the privileged roles
ALL=$(api GET "/roles?max=-1")
if ! printf %s "$ALL" | python3 -c "import sys,json; sys.exit(not any(r['name']=='mfa-pflicht' for r in json.load(sys.stdin)))"; then
  api POST "/roles" -d '{"name":"mfa-pflicht","description":"Zweiter Faktor Pflicht (TOTP)"}'
fi
MFA=$(api GET "/roles/mfa-pflicht")
for r in $ROLES; do
  PARTS=$(api GET "/roles/$r/composites")
  printf %s "$PARTS" | python3 -c "import sys,json; sys.exit(not any(r['name']=='mfa-pflicht' for r in json.load(sys.stdin)))" \
    || api POST "/roles/$r/composites" -d "[$MFA]"
done

# 3. Flow copy
if [ -z "$ID" ]; then
  api POST "/authentication/flows/browser/copy" -d "{\"newName\":\"$FLOW\"}"
  FORMS="$FLOW forms"
  # Realms created with Keycloak 26.3 or later call the subflow "Conditional 2FA", older ones "Conditional OTP".
  COND="$FLOW Browser - Conditional 2FA"
  FOUND=$(find_exec "$FLOW" "$COND" 1)
  [ -n "$FOUND" ] || COND="$FLOW Browser - Conditional OTP"
  # 3a. Existing conditional OTP: only for users WITHOUT mfa-pflicht (avoids a double prompt)
  api POST "/authentication/flows/$(urlenc "$COND")/executions/execution" -d '{"provider":"conditional-user-role"}'
  E=$(exec_id "$FLOW" "Condition - user role" 2)
  setreq "$E" REQUIRED
  api POST "/authentication/executions/$E/config" -d '{"alias":"not-mfa-pflicht","config":{"condUserRole":"mfa-pflicht","negate":"true"}}'
  # 3b. New conditional subflow: mfa-pflicht -> OTP form required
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

# 4. Bind only a flow that really enforces TOTP
PROBLEMS=$(flow_problems)
[ -z "$PROBLEMS" ] || fail "the flow '$FLOW' is incomplete and was NOT bound to the realm: $PROBLEMS. Run the script again."
REALM=$(api GET "")
BOUND=$(printf %s "$REALM" | python3 -c "import sys,json; print(json.load(sys.stdin).get('browserFlow') or '')" | tr -d '\r')
if [ "$BOUND" = "$FLOW-level" ]; then
  # Binding browser-mfa would take the level out of the tokens, and Auth__SecondFactor=Enforce would refuse everybody.
  echo "The flow '$FLOW-level' stays bound. Run configure-level.sh to check it."
elif [ "$BOUND" != "$FLOW" ]; then
  api PUT "" -d "{\"browserFlow\":\"$FLOW\"}"
fi
echo "MFA flow active in realm $KC_REALM for roles: $ROLES"
