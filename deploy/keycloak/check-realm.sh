#!/bin/sh
# Read-only check of a Keycloak realm against the baseline in deploy/keycloak/README.md (Keycloak 26).
# Prints one PASS/FAIL line per check and exits with 1 if any check failed. Changes nothing, prints no secrets.
#
# Usage: KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token> ./check-realm.sh
#
# The token needs read access to the realm (e.g. the realm-management roles view-realm, view-clients, view-users,
# view-events, or realm-admin). Optional: MFA_ROLES (as for configure-mfa.sh), MFA_FLOW (default browser-mfa),
# REQUIRE_LEVEL=1 (fail if the realm is not prepared for Auth__SecondFactor=Enforce, see configure-level.sh),
# MAX_ACCESS_TOKEN_SECONDS (900), MAX_SSO_IDLE_SECONDS (3600), MAX_SSO_MAX_SECONDS (43200), MIN_PASSWORD_LENGTH (12).
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_TOKEN:?}"
A="$KC_URL/admin/realms/$KC_REALM"
# Python on Windows ends its lines with CRLF; the CR must not get into ids and URLs.
KC_TOKEN=$(printf %s "$KC_TOKEN" | tr -d '\r')
export PYTHONUTF8=1
py() { rc=0; o=$(python3 "$@") || rc=$?; printf "%s\n" "$o" | tr -d "\r"; return $rc; }
T=$(mktemp -d)
trap 'rm -rf "$T"' EXIT
# GET only. The token goes through a curl config on stdin, so it is not visible in the process list.
get() { printf 'header = "Authorization: Bearer %s"\n' "$KC_TOKEN" | curl -fsS -K - -H "Accept: application/json" "$A$1" -o "$2" \
  || { echo "check-realm: cannot read $1 (HTTP error or no permission)" >&2; exit 2; }; }
urlenc() { printf %s "$1" | sed 's/ /%20/g'; }

get "" "$T/realm.json"
get "/clients?max=-1" "$T/clients.json"
get "/roles?max=-1" "$T/roles.json"
FLOW=$(py -c "import json,sys; print(json.load(open(sys.argv[1])).get('browserFlow',''))" "$T/realm.json")
echo "$FLOW" > "$T/flowname"
if [ -n "$FLOW" ] && curl -fsS -o /dev/null -K - "$A/authentication/flows/$(urlenc "$FLOW")/executions" <<EOC 2>/dev/null
header = "Authorization: Bearer $KC_TOKEN"
EOC
then
  get "/authentication/flows/$(urlenc "$FLOW")/executions" "$T/exec.json"
  mkdir "$T/cfg"
  for c in $(py -c "
import sys,json
for e in json.load(open(sys.argv[1])):
    if (e.get('providerId') or '').startswith('conditional-') and e.get('authenticationConfig'): print(e['authenticationConfig'])" "$T/exec.json"); do
    get "/authentication/config/$c" "$T/cfg/$c.json"
  done
fi
# Second factor in the token (configure-level.sh)
case "$FLOW" in *-level)
  get "/client-scopes" "$T/scopes.json"
  for a in delete_credential CONFIGURE_TOTP; do get "/authentication/required-actions/$a/config" "$T/action-$a.json"; done;;
esac
# Roles that must be part of mfa-pflicht (same list as configure-mfa.sh)
mkdir "$T/comp"
for r in ${MFA_ROLES:-praesident vizepraesident kassier rechnungspruefer admin}; do
  curl -fsS -o "$T/comp/$r.json" -K - "$A/roles/$r/composites" <<EOC 2>/dev/null || echo '[]' > "$T/comp/$r.json"
header = "Authorization: Bearer $KC_TOKEN"
EOC
done
# Password reset flow with the settings of its steps
mkdir "$T/rcfg"
RESET=$(py -c "
import json,sys
r=json.load(open(sys.argv[1]))
print(r.get('resetCredentialsFlow','') if r.get('resetPasswordAllowed') else '')" "$T/realm.json")
if [ -n "$RESET" ]; then
  get "/authentication/flows/$(urlenc "$RESET")/executions" "$T/reset.json"
  for c in $(py -c "
import sys,json
for e in json.load(open(sys.argv[1])):
    if e.get('authenticationConfig'): print(e['authenticationConfig'])" "$T/reset.json"); do
    get "/authentication/config/$c" "$T/rcfg/$c.json"
  done
fi
# Service accounts: user and role mappings
mkdir "$T/sa"
for id in $(py -c "
import sys,json
for c in json.load(open(sys.argv[1])):
    if c.get('serviceAccountsEnabled'): print(c['id'])" "$T/clients.json"); do
  get "/clients/$id/service-account-user" "$T/sa/$id.user.json"
  uid=$(py -c "import json,sys; print(json.load(open(sys.argv[1]))['id'])" "$T/sa/$id.user.json")
  get "/users/$uid/role-mappings" "$T/sa/$id.roles.json"
done

py - "$T" "${MFA_FLOW:-browser-mfa}" "${MFA_ROLES:-praesident vizepraesident kassier rechnungspruefer admin}" <<'PY'
import sys, os, json, re
from urllib.parse import urlsplit
T, WANT_FLOW, ROLES = sys.argv[1], sys.argv[2], sys.argv[3].split()
env = lambda k, d: int(os.environ.get(k, d))
MAX_AT, MAX_IDLE, MAX_SSO, MIN_PW = env('MAX_ACCESS_TOKEN_SECONDS', 900), env('MAX_SSO_IDLE_SECONDS', 3600), env('MAX_SSO_MAX_SECONDS', 43200), env('MIN_PASSWORD_LENGTH', 12)
load = lambda p: json.load(open(os.path.join(T, p)))
realm, clients, roles = load('realm.json'), load('clients.json'), load('roles.json')
failed = 0
def check(name, problems):
    global failed
    if problems:
        failed += 1
        print('FAIL  %s: %s' % (name, '; '.join(problems)))
    else:
        print('PASS  %s' % name)

public = [c for c in clients if c.get('publicClient')]
# Keycloak's own clients (relative redirect URIs, managed by Keycloak) are only checked for direct grants and implicit flow.
BUILTIN = {'account', 'account-console', 'security-admin-console', 'admin-cli', 'broker', 'realm-management'}
own_public = [c for c in public if c['clientId'] not in BUILTIN]
names = lambda cs: ', '.join(sorted(c['clientId'] for c in cs))
check('no direct access grants on public clients', ['enabled on ' + names(x)] if (x := [c for c in public if c.get('directAccessGrantsEnabled')]) else [])
check('no implicit flow on any client', ['enabled on ' + names(x)] if (x := [c for c in clients if c.get('implicitFlowEnabled')]) else [])

def uri_problems(c):
    out = []
    for u in c.get('redirectUris') or []:
        if u.strip() == '*': out.append('%s: redirect URI "*"' % c['clientId']); continue
        s = urlsplit(u)
        host = s.netloc
        if not s.scheme or not host or '*' in s.scheme or '*' in host: out.append('%s: wildcard or missing host in a redirect URI' % c['clientId'])
        elif '*' in (s.query or '') or '*' in (s.fragment or '') or re.search(r'\*.', s.path): out.append('%s: wildcard in the middle of a redirect URI' % c['clientId'])
        elif s.scheme == 'http' and s.hostname not in ('localhost', '127.0.0.1', '[::1]', '::1'): out.append('%s: plain http redirect URI for a non-local host' % c['clientId'])
    for o in c.get('webOrigins') or []:
        if '*' in o and o != '+': out.append('%s: wildcard web origin' % c['clientId'])
    return out
check('exact redirect URIs without wildcard host (app clients)', [p for c in own_public for p in uri_problems(c)])
# A trailing "/*" path wildcard is allowed but worth a look.
tw = [c['clientId'] for c in own_public for u in c.get('redirectUris') or [] if u.endswith('*') and u.strip() != '*']
if tw: print('INFO  trailing path wildcard in redirect URIs of: %s (host stays fixed; prefer exact URIs in production)' % ', '.join(sorted(set(tw))))
check('PKCE S256 on the app\'s public clients with standard flow',
      ['missing on ' + names(x)] if (x := [c for c in own_public if c.get('standardFlowEnabled', True) and (c.get('attributes') or {}).get('pkce.code.challenge.method') != 'S256']) else [])

bf = []
if not realm.get('bruteForceProtected'): bf.append('brute force protection is off')
else:
    if realm.get('permanentLockout'): bf.append('permanent lockout is on (temporary lockout expected)')
    if not 1 <= (realm.get('failureFactor') or 0) <= 10: bf.append('failureFactor %s (expected 1 to 10)' % realm.get('failureFactor'))
    if (realm.get('maxFailureWaitSeconds') or 0) < 300 and not realm.get('permanentLockout'): bf.append('maxFailureWaitSeconds %s (expected at least 300)' % realm.get('maxFailureWaitSeconds'))
check('brute force protection with temporary lockout', bf)

pol = realm.get('passwordPolicy') or ''
m = re.search(r'length\((\d+)\)', pol)
pp = []
if not m or int(m.group(1)) < MIN_PW: pp.append('length(%d) or more missing' % MIN_PW)
if 'notUsername' not in pol: pp.append('notUsername missing')
check('password policy', pp)

rt = []
if not realm.get('revokeRefreshToken'): rt.append('refresh tokens are not rotated (revokeRefreshToken off)')
if (realm.get('refreshTokenMaxReuse') or 0) != 0: rt.append('refreshTokenMaxReuse %s (expected 0)' % realm.get('refreshTokenMaxReuse'))
check('refresh token rotation', rt)

lt = []
for key, mx in (('accessTokenLifespan', MAX_AT), ('ssoSessionIdleTimeout', MAX_IDLE), ('ssoSessionMaxLifespan', MAX_SSO)):
    v = realm.get(key) or 0
    if v <= 0 or v > mx: lt.append('%s %s (expected 1 to %d)' % (key, v, mx))
check('token and session lifetimes', lt)

ev = []
if not realm.get('eventsEnabled'): ev.append('login events are off')
if not realm.get('adminEventsEnabled'): ev.append('admin events are off')
check('events', ev)

check('sslRequired', [] if realm.get('sslRequired') in ('all', 'external') else ['sslRequired is "%s" (expected all or external)' % realm.get('sslRequired')])

# MFA: flow bound, structure, composite role, no client override
mfa = []
flow = realm.get('browserFlow', '')
# configure-level.sh binds a copy of the flow; a copy puts its own name before the names of the subflows.
LEVEL_FLOW = WANT_FLOW + '-level'
px = LEVEL_FLOW + ' ' if flow == LEVEL_FLOW else ''
base = WANT_FLOW if px else flow
if flow not in (WANT_FLOW, LEVEL_FLOW): mfa.append('browser flow of the realm is "%s", not "%s"' % (flow, WANT_FLOW))
over = [c['clientId'] for c in clients if (c.get('authenticationFlowBindingOverrides') or {}).get('browser')]
if over: mfa.append('browser flow overridden on client(s): ' + ', '.join(sorted(over)))
if os.path.exists(os.path.join(T, 'exec.json')) and flow:
    rows = load('exec.json')
    cfgs = {f[:-5]: load('cfg/' + f) for f in os.listdir(os.path.join(T, 'cfg'))} if os.path.isdir(os.path.join(T, 'cfg')) else {}
    root = {'name': flow, 'children': []}; path = [root]
    for e in rows:
        node = {'name': e.get('displayName'), 'provider': e.get('providerId'), 'req': e.get('requirement'),
                'config': cfgs.get(e.get('authenticationConfig') or '', {}).get('config', {}), 'children': []}
        del path[e['level'] + 1:]; path[-1]['children'].append(node); path.append(node)
    child = lambda n, **w: next((c for c in n['children'] if all(c[k] == v for k, v in w.items())), None)
    cond = lambda n, neg: any(c['provider'] == 'conditional-user-role' and c['req'] == 'REQUIRED' and c['config'].get('condUserRole') == 'mfa-pflicht' and (c['config'].get('negate') == 'true') == neg for c in n['children'])
    forms = child(root, name=px + base + ' forms')
    if not forms or forms['req'] not in ('ALTERNATIVE', 'REQUIRED'): mfa.append('login forms subflow missing or disabled'); forms = {'children': []}
    pw = child(forms, provider='auth-username-password-form', req='REQUIRED')
    if not pw: mfa.append('password form missing or not REQUIRED')
    sub = child(forms, name=px + 'MFA by role')
    if not sub: mfa.append('subflow "MFA by role" missing')
    else:
        if sub['req'] != 'CONDITIONAL': mfa.append('"MFA by role" is not CONDITIONAL')
        if pw and forms['children'].index(sub) < forms['children'].index(pw): mfa.append('"MFA by role" comes before the password form')
        if not cond(sub, False): mfa.append('"MFA by role" lacks a REQUIRED condition for the role mfa-pflicht')
        if sum(1 for c in sub['children'] if (c['provider'] or '').startswith('conditional-')) != 1: mfa.append('"MFA by role" must have exactly one condition')
        if not child(sub, provider='auth-otp-form', req='REQUIRED'): mfa.append('OTP form in "MFA by role" missing or not REQUIRED')
    opt = next((c for c in forms['children'] if c['name'] in (px + base + ' Browser - Conditional 2FA', px + base + ' Browser - Conditional OTP')), None)
    if opt and opt['req'] != 'DISABLED' and not cond(opt, True): mfa.append('optional OTP subflow does not exclude mfa-pflicht')
elif flow:
    mfa.append('cannot read the executions of flow "%s"' % flow)
if not any(r['name'] == 'mfa-pflicht' for r in roles): mfa.append('role mfa-pflicht missing')
for r in ROLES:
    p = os.path.join(T, 'comp', r + '.json')
    if not any(c['name'] == 'mfa-pflicht' for c in (load('comp/' + r + '.json') if os.path.exists(p) else [])):
        mfa.append('role %s is not covered by mfa-pflicht (or does not exist)' % r)
check('MFA flow bound and enforced, no client override', mfa)

# Second factor in the token: the level is given only after a TOTP code was entered (configure-level.sh)
lv, title = [], 'second factor in the token (Auth__SecondFactor)'
if flow != LEVEL_FLOW:
    if os.environ.get('REQUIRE_LEVEL', '') not in ('', '0'): check(title, ['flow "%s" is not bound: with Enforce the API refuses every privileged user' % LEVEL_FLOW])
    else: print('INFO  %s is not set up: the API setting must stay Off or Report (see configure-level.sh)' % title)
else:
    mark = child(forms, name=LEVEL_FLOW + ' code entered')
    have = [(c['provider'], c['config']) for c in mark['children'] if c['req'] == 'REQUIRED'] if mark and mark['req'] == 'CONDITIONAL' else []
    age = max([int(c.get('loa-max-age') or 0) for p, c in have if p == 'conditional-level-of-authentication'] or [0])
    want = [('conditional-credential', {'credentials': 'otp', 'included': 'true'}), ('conditional-level-of-authentication', {'loa-condition-level': '2', 'loa-max-age': str(age)}), ('allow-access-authenticator', {})]
    if not have or len(have) != len(mark['children']) or sorted(have, key=str) != sorted(want, key=str): lv.append('subflow "%s code entered" missing or not as expected' % LEVEL_FLOW)
    elif [c for c in forms['children'] if c['req'] != 'DISABLED'][-1] is not mark: lv.append('subflow "%s code entered" is not the last step' % LEVEL_FLOW)
    elif age < max(realm.get(k) or 0 for k in ('ssoSessionMaxLifespan', 'ssoSessionMaxLifespanRememberMe')): lv.append('the level ends after %d s, before the session' % age)
    if sum(e.get('providerId') == 'conditional-level-of-authentication' for e in rows) > 1: lv.append('more than one condition for the level of authentication')
    def names_of(o):
        try: return {k: int(v) for k, v in json.loads((o.get('attributes') or {}).get('acr.loa.map') or '{}').items()}
        except (ValueError, AttributeError): return {'unreadable': 0}
    if [(k, v) for k, v in names_of(realm).items() if k == 'mfa' or v == 2] != [('mfa', 2)]: lv.append('the realm does not name level 2, and only level 2, "mfa" (acr.loa.map)')
    for c in own_public:
        if 'acr' not in (c.get('defaultClientScopes') or []): lv.append('%s lacks the default scope "acr"' % c['clientId'])
        if names_of(c): lv.append('%s has level names of its own' % c['clientId'])
    scope = next((x for x in load('scopes.json') if x['name'] == 'acr'), {})
    if not any(m.get('protocolMapper') == 'oidc-acr-mapper' and (m.get('config') or {}).get('access.token.claim') == 'true' for m in scope.get('protocolMappers') or []): lv.append('the scope "acr" does not write the level into the access token')
    for a in ('delete_credential', 'CONFIGURE_TOTP'):
        if (load('action-%s.json' % a).get('config') or {}).get('max_auth_age') != '0': lv.append('the action %s does not ask for a new login' % a)
    check(title, lv)

# Password reset: off, or a flow in which the mailbox alone never replaces the second factor (configure-reset.sh)
rp = []
if realm.get('resetPasswordAllowed'):
    root = {'children': []}; path = [root]
    for e in load('reset.json') if os.path.exists(os.path.join(T, 'reset.json')) else []:
        c = e.get('authenticationConfig')
        node = {'name': e.get('displayName'), 'provider': e.get('providerId'), 'req': e.get('requirement'),
                'config': load('rcfg/' + c + '.json').get('config', {}) if c else {}, 'children': []}
        del path[e['level'] + 1:]; path[-1]['children'].append(node); path.append(node)
    def enabled(n):
        for c in n['children']:
            if c['req'] != 'DISABLED': yield c; yield from enabled(c)
    top = [n for n in root['children'] if n['req'] != 'DISABLED']
    mail = next((n for n in top if n['provider'] == 'reset-credential-email'), None)
    if not mail or mail['req'] != 'REQUIRED': rp.append('"Send Reset Email" is missing or not REQUIRED')
    elif mail['config'].get('force-login') != 'true': rp.append('"Send Reset Email" does not force a new login: the mail link signs in without the second factor')
    if any(n['provider'] == 'reset-otp' for n in enabled(root)): rp.append('"Reset OTP" is enabled: the mail link lets the user set up a new second factor')
    has, guard = 'Reset - has TOTP', 'Reset - privileged without TOTP'
    def subflow(name, want):
        n = next((n for n in top if n['name'] == name and n['req'] == 'CONDITIONAL'), None)
        have = [(c['provider'], {k: v for k, v in c['config'].items() if k != 'denyErrorMessage'}) for c in n['children'] if c['req'] == 'REQUIRED'] if n else []
        return top.index(n) if n and len(have) == len(n['children']) and sorted(have, key=str) == sorted(want, key=str) else -1
    h = subflow(has, [('conditional-user-configured', {}), ('auth-conditional-otp-form', {'defaultOtpOutcome': 'skip'})])
    g = subflow(guard, [('conditional-user-role', {'condUserRole': 'mfa-pflicht', 'negate': 'false'}),
                        ('conditional-sub-flow-executed', {'flow_to_check': has, 'check_result': 'not-executed'}), ('deny-access-authenticator', {})])
    if not (mail and top.index(mail) < h < g): rp.append('privileged users without TOTP are not excluded: they could set it up with the mail alone')
check('password reset off or safe', rp)
# Without a Home URL the page after the new password has no link (keycloak.v2; the theme vereinsmeier also uses VM_THEME_APP_URL).
nl = [c for c in own_public if c.get('standardFlowEnabled') and not c.get('baseUrl')]
if realm.get('resetPasswordAllowed') and nl: print('INFO  no Home URL on: %s (the last page of a password reset may have no link)' % names(nl))

# Service accounts (invitation client): confidential, no browser flows, only manage-users of realm-management
sa = []
saclients = [c for c in clients if c.get('serviceAccountsEnabled')]
if not saclients: sa.append('no client with a service account found (expected the invitation client)')
for c in saclients:
    n = c['clientId']
    if c.get('publicClient'): sa.append('%s is a public client' % n)
    if c.get('directAccessGrantsEnabled'): sa.append('%s has direct access grants' % n)
    if c.get('standardFlowEnabled'): sa.append('%s has the standard flow on' % n)
    m = load('sa/%s.roles.json' % c['id'])
    realm_roles = [r['name'] for r in (m.get('realmMappings') or []) if not r['name'].startswith('default-roles-')]
    if realm_roles: sa.append('%s has realm roles: %s' % (n, ', '.join(sorted(realm_roles))))
    cm = {k: sorted(r['name'] for r in v.get('mappings', [])) for k, v in (m.get('clientMappings') or {}).items()}
    for k, v in cm.items():
        if not (k == 'realm-management' and v == ['manage-users']): sa.append('%s has client roles %s: %s' % (n, k, ', '.join(v)))
    if cm.get('realm-management') != ['manage-users']: sa.append('%s lacks the role realm-management/manage-users' % n)
check('invitation service account holds only manage-users', sa)

rg = []
if realm.get('registrationAllowed'): rg.append('self-registration is on')
if realm.get('duplicateEmailsAllowed'): rg.append('duplicate emails are allowed')
check('no registration', rg)
print('%s' % ('RESULT  %d check(s) failed' % failed if failed else 'RESULT  all checks passed'))
sys.exit(1 if failed else 0)
PY
