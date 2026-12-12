#!/bin/sh
# Lets a Keycloak realm (Keycloak 26) write into the token whether the second factor was used, so that the API can check it
# itself (Auth__SecondFactor). Who has to enter a code at the login does not change.
#
#   * Flow "browser-mfa-level" (copy of "browser-mfa") with one more subflow at the end: if a TOTP code was entered in this
#     login, the session gets level 2. It looks at the code that was entered, not at the role or at the configuration.
#   * The realm calls level 2 "mfa": tokens of such a session carry "acr": "mfa".
#   * The public clients of the app get the default client scope "acr", if they lack it.
#   * Adding or removing a TOTP device in the account console always asks for password and code again
#     (Keycloak's default: not within 5 minutes after the login).
#
# Usage: KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token> ./configure-level.sh
#        DRY_RUN=1 prints what would change and sends only GET requests.
#        APP_CLIENTS="vereinsmeier-web" names the clients of the app (default: all public clients except Keycloak's own).
#
# Run configure-mfa.sh first. Safe to run again, also after an abort: the flow is bound last and only after it was checked
# completely. An incomplete flow in use is never touched (exit code 1). A correct realm stays unchanged.
# Nobody is signed out. People who are signed in get the level with their next login.
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_TOKEN:?}"
export KC_URL KC_REALM KC_TOKEN DRY_RUN="${DRY_RUN:-}" APP_CLIENTS="${APP_CLIENTS:-}" PYTHONUTF8=1
python3 - <<'PY'
import json, os, sys, urllib.error, urllib.request
from urllib.parse import quote
SOURCE, FLOW, ROLE = 'browser-mfa', 'browser-mfa-level', 'mfa-pflicht'
MARKER = FLOW + ' code entered'
NAME, LEVEL = 'mfa', 2
# Longer than any session. With a shorter time the level would get lost during a session.
MAX_AGE = 30 * 24 * 3600
FRESH = ('delete_credential', 'CONFIGURE_TOTP')
OWN = {'account', 'account-console', 'security-admin-console', 'admin-cli', 'broker', 'realm-management'}
BASE = os.environ['KC_URL'].rstrip('/') + '/admin/realms/' + quote(os.environ['KC_REALM'].strip(), safe='')
TOKEN, DRY = os.environ['KC_TOKEN'].strip(), os.environ['DRY_RUN'] not in ('', '0')

def fail(text):
    sys.exit('configure-level: ' + text)
def api(method, path, body=None):
    if DRY and method != 'GET': raise AssertionError('dry run')
    r = urllib.request.Request(BASE + path, method=method, data=None if body is None else json.dumps(body).encode(),
                               headers={'Authorization': 'Bearer ' + TOKEN, 'Content-Type': 'application/json'})
    try:
        with urllib.request.urlopen(r, timeout=30) as res: data = res.read()
    except urllib.error.HTTPError as e: fail('%s %s: HTTP %s. Run the script again.' % (method, path or '/', e.code))
    except OSError as e: fail('%s %s: %s. Run the script again.' % (method, path or '/', e))
    return json.loads(data) if data else None
def change(text, *call):
    print(('would ' if DRY else '') + text)
    if not DRY: api(*call)
executions = lambda flow: api('GET', '/authentication/flows/%s/executions' % quote(flow))

MARKER_STEPS = [('conditional-credential', {'credentials': 'otp', 'included': 'true'}),
                ('conditional-level-of-authentication', {'loa-condition-level': str(LEVEL), 'loa-max-age': str(MAX_AGE)}),
                ('allow-access-authenticator', {})]

def problems(flow, marker):
    """What is wrong with the flow; an empty list means: TOTP is enforced by role and (marker) the level is right."""
    prefix = flow + ' ' if marker else ''   # a copy puts its own name before the names of the subflows
    root = {'children': []}; path = [root]; levels = 0
    for e in executions(flow):
        cfg = api('GET', '/authentication/config/' + e['authenticationConfig']).get('config', {}) if e.get('authenticationConfig') else {}
        node = {'name': e.get('displayName'), 'provider': e.get('providerId'), 'req': e.get('requirement'), 'config': cfg, 'children': []}
        levels += node['provider'] == 'conditional-level-of-authentication'
        del path[e['level'] + 1:]; path[-1]['children'].append(node); path.append(node)
    def child(node, **want): return next((c for c in node['children'] if all(c[k] == v for k, v in want.items())), None)
    def condition(node, negate):
        return any(c['provider'] == 'conditional-user-role' and c['req'] == 'REQUIRED' and c['config'].get('condUserRole') == ROLE
                   and (c['config'].get('negate') == 'true') == negate for c in node['children'])
    forms = child(root, name=prefix + SOURCE + ' forms')
    if not forms or forms['req'] not in ('ALTERNATIVE', 'REQUIRED'): return ['the subflow with the login forms is missing or disabled']
    out = []
    steps = [c for c in forms['children'] if c['req'] != 'DISABLED']
    optional = next((c for c in steps if c['name'] in [prefix + SOURCE + ' Browser - Conditional ' + x for x in ('2FA', 'OTP')]), None)
    mfa, mark = child(forms, name=prefix + 'MFA by role'), child(forms, name=MARKER)
    if not steps or steps[0]['provider'] != 'auth-username-password-form' or steps[0]['req'] != 'REQUIRED': out.append('the password form is not the first step or not REQUIRED')
    if not mfa or mfa['req'] != 'CONDITIONAL': out.append('the subflow "MFA by role" is missing or not CONDITIONAL')
    else:
        if not condition(mfa, False) or sum((c['provider'] or '').startswith('conditional-') for c in mfa['children']) != 1:
            out.append('"MFA by role" must have exactly one condition, REQUIRED, for the role ' + ROLE)
        if not child(mfa, provider='auth-otp-form', req='REQUIRED'): out.append('the OTP form in "MFA by role" is missing or not REQUIRED')
    if optional and not condition(optional, True): out.append('the optional OTP subflow does not exclude the role ' + ROLE)
    if marker:
        have = [(c['provider'], c['config']) for c in mark['children'] if c['req'] == 'REQUIRED'] if mark and mark['req'] == 'CONDITIONAL' else []
        if not have or len(have) != len(mark['children']) or sorted(have, key=str) != sorted(MARKER_STEPS, key=str): out.append('the subflow "%s" is missing or not as expected' % MARKER)
        elif steps[-1] is not mark: out.append('the subflow "%s" is not the last step' % MARKER)
    if levels != int(marker): out.append('the flow has %d conditions for the level of authentication instead of %d' % (levels, int(marker)))
    return out

def build():
    flow = '/authentication/flows/%s' % quote(FLOW)
    def require(e, requirement): api('PUT', flow + '/executions', dict(e, requirement=requirement))
    api('POST', '/authentication/flows/%s/copy' % quote(SOURCE), {'newName': FLOW})
    api('POST', '/authentication/flows/%s/executions/flow' % quote('%s %s forms' % (FLOW, SOURCE)), {'alias': MARKER, 'type': 'basic-flow', 'provider': 'registration-page-form'})
    require(next(e for e in executions(FLOW) if e['displayName'] == MARKER), 'CONDITIONAL')
    for provider, config in MARKER_STEPS:
        api('POST', '/authentication/flows/%s/executions/execution' % quote(MARKER), {'provider': provider})
        step = [e for e in executions(FLOW) if e.get('providerId') == provider][-1]
        require(step, 'REQUIRED')
        if config: api('POST', '/authentication/executions/%s/config' % step['id'], {'alias': '%s %s' % (MARKER, provider), 'config': config})

# 1. Read and check everything first: nothing has been changed when the script stops here.
realm = api('GET', '')
bound = realm.get('browserFlow')
flows = {f['alias']: f['id'] for f in api('GET', '/authentication/flows')}
clients = api('GET', '/clients?max=-1')
wrong = problems(FLOW, True) if FLOW in flows else ['missing']
used = (['the realm'] if bound == FLOW else []) + ['client ' + c['clientId'] for c in clients if flows.get(FLOW) in (c.get('authenticationFlowBindingOverrides') or {}).values()]
if FLOW in flows and wrong and used:
    fail('the flow "%s" is in use (%s) but not as expected: %s.\nNothing was changed. Set Auth__SecondFactor of the API to Report, bind the flow "%s"\n'
         '(Authentication -> %s -> Action -> Bind flow), then run this script again.' % (FLOW, ', '.join(used), '; '.join(wrong), SOURCE, SOURCE))
if wrong:
    source = problems(SOURCE, False) if SOURCE in flows else ['missing']
    if source: fail('the flow "%s" does not enforce TOTP: %s.\nNothing was changed. Run configure-mfa.sh first.' % (SOURCE, '; '.join(source)))
if bound not in (SOURCE, FLOW):
    fail('the browser flow of the realm is "%s", not "%s". Nothing was changed. Run configure-mfa.sh first.' % (bound, SOURCE))
over = [c['clientId'] for c in clients if (c.get('authenticationFlowBindingOverrides') or {}).get('browser')]
if over: fail('the client(s) %s override the browser flow and would get no level. Nothing was changed. Remove the override first.' % ', '.join(over))
longest = max(realm.get(k) or 0 for k in ('ssoSessionMaxLifespan', 'ssoSessionMaxLifespanRememberMe'))
if longest > MAX_AGE: fail('sessions of this realm may last %d s, the level is valid for %d s. Nothing was changed. Shorten the sessions first.' % (longest, MAX_AGE))

try: names = {k: int(v) for k, v in json.loads((realm.get('attributes') or {}).get('acr.loa.map') or '{}').items()}
except (ValueError, AttributeError): fail('the realm attribute acr.loa.map is not readable. Nothing was changed.')
if names.get(NAME, LEVEL) != LEVEL or any(v == LEVEL and k != NAME for k, v in names.items()):
    fail('the realm already uses the level names %s in another way; "%s" must be the only name of level %d. Nothing was changed.' % (names, NAME, LEVEL))

wanted = os.environ['APP_CLIENTS'].split()
app = [c for c in clients if (c['clientId'] in wanted if wanted else c.get('publicClient') and c.get('standardFlowEnabled') and c['clientId'] not in OWN)]
if not app or set(wanted) - {c['clientId'] for c in app}: fail('client of the app not found. Nothing was changed. Set APP_CLIENTS.')
for c in app:
    if (c.get('attributes') or {}).get('acr.loa.map') not in (None, '', '{}'): fail('the client %s has level names of its own. Nothing was changed. Remove them first (Advanced -> ACR to LoA Mapping).' % c['clientId'])
scope = next((s for s in api('GET', '/client-scopes') if s['name'] == 'acr'), None)
if not any(m.get('protocolMapper') == 'oidc-acr-mapper' and (m.get('config') or {}).get('access.token.claim') == 'true' for m in (scope or {}).get('protocolMappers') or []):
    fail('the client scope "acr" with the mapper "acr loa level" (added to the access token) is missing. Nothing was changed. Create it first.')

# 2. Everything that has no effect on a login
if names.get(NAME) != LEVEL:
    change('give level %d the name "%s"' % (LEVEL, NAME), 'PUT', '', {'attributes': dict(realm.get('attributes') or {}, **{'acr.loa.map': json.dumps(dict(names, **{NAME: LEVEL}))})})
for c in app:
    if 'acr' not in (c.get('defaultClientScopes') or []):
        if 'acr' in (c.get('optionalClientScopes') or []):
            change('remove "acr" from the optional scopes of ' + c['clientId'], 'DELETE', '/clients/%s/optional-client-scopes/%s' % (c['id'], scope['id']))
        change('add the default scope "acr" to ' + c['clientId'], 'PUT', '/clients/%s/default-client-scopes/%s' % (c['id'], scope['id']))
for action in FRESH:
    path = '/authentication/required-actions/%s/config' % action
    config = (api('GET', path) or {}).get('config') or {}
    if config.get('max_auth_age') != '0':
        change('always ask for a new login before the action %s in the account console' % action, 'PUT', path, {'config': dict(config, max_auth_age='0')})

# 3. The flow, bound last
if wrong:
    if FLOW in flows: change('delete the incomplete flow "%s", which is not in use (%s)' % (FLOW, '; '.join(wrong)), 'DELETE', '/authentication/flows/' + flows[FLOW])
    print('%s the flow "%s" as a copy of "%s" that records an entered TOTP code as level %d' % ('would build' if DRY else 'build', FLOW, SOURCE, LEVEL))
    if not DRY:
        build()
        wrong = problems(FLOW, True)
        if wrong: fail('the flow "%s" is incomplete and was NOT bound to the realm: %s. Run the script again.' % (FLOW, '; '.join(wrong)))
if bound != FLOW:
    change('bind "%s" as the browser flow of the realm (was "%s"; bind that one to go back)' % (FLOW, bound), 'PUT', '', {'browserFlow': FLOW})
else: print('browser flow "%s" is bound and complete' % FLOW)
PY
