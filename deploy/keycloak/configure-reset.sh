#!/bin/sh
# Makes "Forgot password" safe in a Keycloak realm (Keycloak 26): access to the mailbox never replaces the second factor.
#
# Builds the flow "reset-mfa" (copy of "reset credentials") and binds it as the reset flow of the realm:
#   * "Send Reset Email" forces a new login after the reset, so the normal login with TOTP follows,
#   * the step that lets the user set up a new TOTP device ("Reset OTP") is disabled,
#   * users with the role mfa-pflicht who have no TOTP device yet cannot reset their password (an administrator helps them):
#     they could otherwise set up the second factor with nothing but the mail.
# It changes nothing else. In particular it does not switch "Forgot password" on or off.
#
# Usage: KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token> ./configure-reset.sh
#        RESET_DENIED_TEXT replaces the text that denied users see after they opened the link from the mail.
#        DRY_RUN=1 prints what would change and sends only GET requests.
#
# Run configure-mfa.sh first. Safe to run again, also after an abort: the flow is bound only after it was checked
# completely. An incomplete flow in use is never touched (exit code 1). A correct realm stays unchanged.
set -eu
: "${KC_URL:?}" "${KC_REALM:?}" "${KC_TOKEN:?}"
export KC_URL KC_REALM KC_TOKEN DRY_RUN="${DRY_RUN:-}" RESET_DENIED_TEXT="${RESET_DENIED_TEXT:-}" PYTHONUTF8=1
python3 - <<'PY'
import json, os, sys, urllib.error, urllib.request
from urllib.parse import quote
FLOW, BUILTIN, ROLE = 'reset-mfa', 'reset credentials', 'mfa-pflicht'
# Gives no reason: that would tell whoever reads the mailbox that the account has special rights.
DENIED = os.environ['RESET_DENIED_TEXT'].strip() or 'Das Passwort kann auf diesem Weg nicht zurückgesetzt werden. Bitte an das Präsidium wenden.'
HAS, GUARD = 'Reset - has TOTP', 'Reset - privileged without TOTP'
BASE = os.environ['KC_URL'].rstrip('/') + '/admin/realms/' + quote(os.environ['KC_REALM'].strip(), safe='')
TOKEN, DRY = os.environ['KC_TOKEN'].strip(), os.environ['DRY_RUN'] not in ('', '0')

def fail(text):
    sys.exit('configure-reset: ' + text)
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
    return None if DRY else api(*call)
executions = lambda: api('GET', '/authentication/flows/%s/executions' % quote(FLOW))

def problems():
    """What is wrong with the flow; an empty list means that it is safe."""
    root = {'children': []}; path = [root]
    for e in executions():
        cfg = api('GET', '/authentication/config/' + e['authenticationConfig'])['config'] if e.get('authenticationConfig') else {}
        node = {'name': e.get('displayName'), 'provider': e.get('providerId'), 'req': e.get('requirement'), 'config': cfg, 'children': []}
        del path[e['level'] + 1:]; path[-1]['children'].append(node); path.append(node)
    top = [n for n in root['children'] if n['req'] != 'DISABLED']
    out = []
    if [n['provider'] or n['name'] for n in top] != ['reset-credentials-choose-user', 'reset-credential-email', 'reset-password', HAS, GUARD]:
        out.append('the enabled steps are not exactly: choose user, send mail, reset password, "%s", "%s"' % (HAS, GUARD))
    if any(n['req'] != ('CONDITIONAL' if n['children'] else 'REQUIRED') for n in top): out.append('a step has the wrong requirement')
    mail = next((n for n in top if n['provider'] == 'reset-credential-email'), None)
    if not mail or mail['config'].get('force-login') != 'true': out.append('"Send Reset Email" does not force a new login')
    def subflow(name, want):
        # The text for denied users may differ, but must not be missing.
        node = next((n for n in top if n['name'] == name), None)
        if not node: return
        have = [(c['provider'], {k: bool(v) if k == 'denyErrorMessage' else v for k, v in c['config'].items()}) for c in node['children'] if c['req'] == 'REQUIRED']
        if len(have) != len(node['children']) or sorted(have, key=str) != sorted(want, key=str): out.append('the subflow "%s" is not as expected' % name)
    subflow(HAS, [('conditional-user-configured', {}), ('auth-conditional-otp-form', {'defaultOtpOutcome': 'skip'})])
    subflow(GUARD, [('conditional-user-role', {'condUserRole': ROLE, 'negate': 'false'}),
                    ('conditional-sub-flow-executed', {'flow_to_check': HAS, 'check_result': 'not-executed'}), ('deny-access-authenticator', {'denyErrorMessage': True})])
    return out

def build():
    flow = '/authentication/flows/%s' % quote(FLOW)
    def require(e, requirement): api('PUT', flow + '/executions', dict(e, requirement=requirement))
    def newest(provider): return [e for e in executions() if e.get('providerId') == provider][-1]
    def configure(e, alias, config): api('POST', '/authentication/executions/%s/config' % e['id'], {'alias': alias, 'config': config})
    api('POST', '/authentication/flows/%s/copy' % quote(BUILTIN), {'newName': FLOW})
    rows = executions()
    mail = next(e for e in rows if e.get('providerId') == 'reset-credential-email')
    if mail.get('authenticationConfig'):
        config = api('GET', '/authentication/config/' + mail['authenticationConfig'])
        api('PUT', '/authentication/config/' + config['id'], dict(config, config=dict(config['config'], **{'force-login': 'true'})))
    else: configure(mail, 'reset-mfa-force-login', {'force-login': 'true'})
    # The only subflow of the built-in flow is the one that resets the TOTP device.
    for e in rows:
        if e.get('authenticationFlow') and e['level'] == 0: require(e, 'DISABLED')
    def subflow(alias, steps):
        api('POST', flow + '/executions/flow', {'alias': alias, 'type': 'basic-flow', 'provider': 'registration-page-form'})
        require(next(e for e in executions() if e['displayName'] == alias), 'CONDITIONAL')
        for provider, name, config in steps:
            api('POST', '/authentication/flows/%s/executions/execution' % quote(alias), {'provider': provider})
            require(newest(provider), 'REQUIRED')
            if config: configure(newest(provider), name, config)
    # Runs without asking for a code; it only records for the next subflow that the user has a TOTP device.
    subflow(HAS, [('conditional-user-configured', '', None), ('auth-conditional-otp-form', 'reset-mfa-no-prompt', {'defaultOtpOutcome': 'skip'})])
    subflow(GUARD, [('conditional-user-role', 'reset-mfa-role', {'condUserRole': ROLE, 'negate': 'false'}),
                    ('conditional-sub-flow-executed', 'reset-mfa-no-totp', {'flow_to_check': HAS, 'check_result': 'not-executed'}),
                    ('deny-access-authenticator', 'reset-mfa-denied', {'denyErrorMessage': DENIED})])

realm = api('GET', '')
bound = realm.get('resetCredentialsFlow')
if not any(r['name'] == ROLE for r in api('GET', '/roles?max=-1')): fail('the role %s is missing. Run configure-mfa.sh first.' % ROLE)
flows = {f['alias']: f['id'] for f in api('GET', '/authentication/flows')}
wrong = problems() if FLOW in flows else ['missing']
if FLOW in flows and wrong and bound == FLOW:
    fail('the flow "%s" is in use but not safe: %s.\nNothing was changed. Switch off "Forgot password" (Realm settings -> Login), bind the flow "%s"\n'
         '(Authentication -> %s -> Action -> Bind flow), then run this script again.' % (FLOW, '; '.join(wrong), BUILTIN, BUILTIN))
if wrong:
    if FLOW in flows: change('delete the incomplete flow "%s", which is not in use (%s)' % (FLOW, '; '.join(wrong)), 'DELETE', '/authentication/flows/' + flows[FLOW])
    print('%s the flow "%s" as a copy of "%s": force login after the reset, no new TOTP device, no reset for %s without TOTP'
          % ('would build' if DRY else 'build', FLOW, BUILTIN, ROLE))
    if not DRY:
        build()
        wrong = problems()
        if wrong: fail('the flow "%s" is incomplete and was NOT bound to the realm: %s. Run the script again.' % (FLOW, '; '.join(wrong)))
if bound != FLOW:
    change('bind "%s" as the reset flow of the realm (was "%s"; bind that one to go back)' % (FLOW, bound), 'PUT', '', {'resetCredentialsFlow': FLOW})
else: print('reset flow "%s" is bound and safe, nothing to change' % FLOW)
print('"Forgot password" is %s in this realm (not changed)' % ('on' if realm.get('resetPasswordAllowed') else 'off'))
PY
