# Keycloak setup for vereinsmeier

Tested with Keycloak 26.8.2 (the version pinned in `deploy/dev/compose.yaml`). Do not run a version below 26.7.2:
26.0 and later are affected by CVE-2026-18963 (password reset without the confirmation by mail). Coming from an older
version, see [Upgrading from 26.0](#upgrading-from-260).

1. Import a realm with the roles `praesident`, `vizepraesident`, `kassier`, `rechnungspruefer`,
   `mitglied`, `admin` and a public client (PKCE S256) whose access tokens carry the audience
   `vereinsmeier-api` (see `deploy/dev/realm-musterverein.json` for a minimal example).
2. Run `configure-mfa.sh` against the realm. It enforces TOTP for every user holding a privileged
   role (setup is forced at the first login) and leaves plain members with password login.
3. Run `configure-reset.sh` (see [Password reset](#password-reset)), also if "Forgot password" stays off.
4. Run `configure-level.sh` (see [Second factor checked by the API](#second-factor-checked-by-the-api)), so that the API
   can check the second factor itself.
5. Run `check-realm.sh` (see [Realm baseline](#realm-baseline-and-check-realmsh)) and fix every `FAIL`.

`configure-mfa.sh` can be run again at any time, also after an abort (network error, expired token):

- It binds the flow `browser-mfa` to the realm only after checking it: subflow "MFA by role" after the password form,
  its condition on the role `mfa-pflicht`, OTP form *Required*.
- An incomplete `browser-mfa` that is not in use is deleted and built again.
- An incomplete `browser-mfa` that is in use (realm or a single client) is left alone: the script names the problem and
  stops with exit code 1 before changing anything. TOTP may not be enforced then. Bind the flow `browser` (*Authentication
  → browser → Action → Bind flow*), remove client overrides, and run the script again at once; until it has finished,
  privileged users sign in without a forced second factor.
- A correct realm stays unchanged. Own changes to `browser-mfa` that weaken these points count as incomplete.
- If the flow `browser-mfa-level` is bound (next section), it stays bound.

Checked 2026-12-12 against Keycloak 26.8.2, with a new realm and with a realm upgraded from 26.0.8: a Kassier without
TOTP is sent to the authenticator setup and is asked for the code at the next login; a member without a privileged role
signs in with the password only.

## Second factor checked by the API

`configure-mfa.sh` makes Keycloak ask for the code. The API can also check that it happened, so that one wrong setting in
Keycloak (another flow bound, a flow override on a client, password grant switched on) does not open the app with a
password alone. `configure-level.sh` prepares the realm, the API setting `Auth__SecondFactor` switches the check on:

| `Auth__SecondFactor` | Request of a privileged role without a proven second factor |
|---|---|
| `Off` (default) | allowed, as before |
| `Report` | allowed; the log gets `Second factor missing: account <id>, ...`, at most one line per account and hour, with the number of requests. Counter for metrics: `vereinsmeier.second_factor.missing` (meter `Vereinsmeier.Security`) |
| `Enforce` | refused with 403 and `"code": "mfa_required"`; the web app shows a notice with the button *Neu anmelden* |

Any other value stops the start of the API. Members without a function, public pages and *Mein Bereich* are never affected.
The order for an installation that is already in use is in
[docs/operations/hardening.md](../../docs/operations/hardening.md#switching-on-the-check-of-the-second-factor).

```sh
export KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token>
DRY_RUN=1 deploy/keycloak/configure-level.sh   # prints what would change, sends only GET requests
deploy/keycloak/configure-level.sh
REQUIRE_LEVEL=1 deploy/keycloak/check-realm.sh
```

The script copies `browser-mfa` to `browser-mfa-level` and adds one subflow at the end: *if a TOTP code was entered in this
login* (Condition - credential), the session gets level 2 (Condition - Level of Authentication). The realm calls this level
`mfa`, and the token carries it as `"acr": "mfa"`. It also adds the default client scope `acr` to the app's public client if it is missing,
and lets the account console always ask for a new login before a TOTP device is added or removed.
Who is asked for a code does not change. The script follows the same rules as `configure-reset.sh`: the flow is bound last
and only after a complete check, an unexpected flow in use is left alone (exit code 1), a correct realm stays unchanged.

- The condition looks at the code that was entered and not at the role. With a condition on the role, the password alone
  would give the level as soon as somebody disables the step that asks for the code (tried out).
- Do not put a condition for the level **into** "MFA by role": the code would then be asked only if the app requests it.

| Login | `acr` in the token |
|---|---|
| Password and TOTP code, also with "remember me"; tokens renewed from it; single sign-on from or to the account console | `mfa` |
| First login in which the TOTP device is set up | `1`: no code was entered at the login form yet. With `Enforce` this person signs in once more |
| Password only (member) | `1`, after single sign-on `0` |
| Session from before `configure-level.sh` | `1` or `0`, until the next login |
| Role given while the person is signed in | `0` or `1`, until a login with code |
| Role no longer part of `mfa-pflicht` | `mfa` if the person has TOTP and enters the code, otherwise `1`: refused until the role is part of it again |
| Password grant, also with a TOTP code | `1` |
| Service account | none |
| Impersonation by an administrator | `0` |

Way back: set `Auth__SecondFactor` to `Report` or `Off`; nothing has to be changed in Keycloak. To remove the level from the realm, do
that **first**, then bind `browser-mfa` (*Authentication → browser-mfa → Action → Bind flow*).

`Auth__RequireMfa` is deprecated. It looked for `otp` in the claim `amr`, which the OTP form of Keycloak 26 does not write,
so it locked out everybody with a privileged role. `true` still works, like `Enforce` but also accepting that claim, and the API logs a warning at start.
`Auth__SecondFactor` wins if both are set.

Checked 2026-12-12 against Keycloak 26.8.2: every row of the table, the scripts (dry run, second run, rebuild, 16 wrong settings), and in a
browser the way from `Off` to `Report` and `Enforce` and back.

## Password reset

With Keycloak's built-in flow "reset credentials", access to the mailbox is enough to get past the second factor: the
link in the mail lets the user set up a **new** TOTP device without the old code and then signs in. Disabling only the
subflow "Reset - Conditional OTP" does not help: the link then signs in without any code, if it is opened in the browser
that requested it. `configure-reset.sh` builds the flow `reset-mfa` and binds it as the reset flow of the realm:

```sh
export KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token>
DRY_RUN=1 deploy/keycloak/configure-reset.sh   # prints what would change, sends only GET requests
deploy/keycloak/configure-reset.sh
```

| User | After the link in the mail |
|---|---|
| With TOTP | sets a new password, is not signed in; the next login asks for the code of the existing device |
| Without TOTP, no privileged role | sets a new password, is not signed in; the next login needs only the new password |
| Privileged role, TOTP not set up yet | is refused, the password stays: otherwise the mailbox alone would be enough to set up the second factor. An administrator sets a temporary password and hands it over in person or by phone |

- The script changes the reset flow of the realm and nothing else. It does not switch *Forgot password* on or off
  (*Realm settings → Login*). Run `configure-mfa.sh` first, it creates the role `mfa-pflicht`.
- It can be run again at any time, with the same rules as `configure-mfa.sh`: the flow is bound only after a complete check,
  an unsafe `reset-mfa` in use is left alone (exit code 1), a correct realm stays unchanged.
- Way back: switch *Forgot password* off, then bind `reset credentials` (*Authentication → reset credentials → Action →
  Bind flow*). Never bind it while *Forgot password* is on.
- Refused users see a German text that names no reason. `RESET_DENIED_TEXT` replaces it when the flow is built. For an
  existing flow, change it in the settings of the step "Deny access".
- The page after the request is the same for every address, also for unknown ones. The refusal only appears after the link
  from the mailbox was opened.
- The link works once and for 5 minutes. A second request does not cancel the first link. The time starts before the mail
  is sent, so 5 minutes are short when a mail server delays mails (greylisting). Recommended: 15 minutes for this link only,
  *Realm settings → Tokens → Override User-Initiated Action Lifespan → Forgot password*.
- After the new password the user is not signed in and sees a page with a link to the login. Set *Home URL* of the app's
  client (*Clients → Settings*) to the address of the app: without it and without this theme that page has **no** link. The
  theme also uses `VM_THEME_APP_URL`.
- Other sessions of the user end with the new password. Keycloak has no setting for this; the theme switches the checkbox
  "Von anderen Geräten abmelden" on by default (`login/password-commons.ftl`), and the user can still clear it. Without
  this theme it is off. Access tokens that were already issued stay valid until they expire.

**"Page has expired" after the request, although the mail arrives.** Keycloak answers the request only when the mail server
has taken the mail. If the connection of the browser breaks in the meantime (proxy, CDN, network), the browser may send the
form again by itself; a reload or a second Enter does the same. The first request has then used up the form, so the second one
gets this page. Keycloak writes no event for it, the mail is sent once and its link works. Keycloak has no setting for sending in
the background, so:

- Use a mail relay near Keycloak that takes a mail at once and queues it. The answer is then fast for everybody. This also
  matters for privacy: for an existing account the answer takes as long as the sending, for an unknown one it comes
  at once, so a slow mail server shows which accounts exist. A small difference remains even with a fast server.
- The first mail after a start of Keycloak is slower than the next ones (in a test with half a CPU about 4 s instead of 1 s, with one
  CPU 2 s instead of 0.3 s, plus the time of the mail server). Give the container at least one CPU. After a restart you can
  request a reset for a test account of your own; opening only the login page or using an unknown address helps less.
- Keycloak gives up after 10 s without an answer of the mail server (event `SEND_RESET_PASSWORD_ERROR`, `email_send_failed`), but the
  page still says that a mail is on its way. Watch for this event.
- The theme sends each form only once, shows "Wird gesendet …" on the button, and says on the expired page to check
  the inbox. Without JavaScript the forms work as before.

Two other ways lead around the second factor and are not covered by the flow:

- *Users → Credentials → Credential reset* with the action *Configure OTP* sends a link that adds a TOTP device without
  asking for the existing one. Do not use it for accounts with a privileged role. With *Update password* alone, the
  existing device stays and the link does not sign in.
- With Keycloak's default, a signed-in user can remove the TOTP device in the account console within 5 minutes after the
  login without entering a code again. `configure-level.sh` sets *Maximum Age of Authentication* to 0 for the actions *Delete Credential* and
  *Configure OTP* (*Authentication → Required actions*): password and code are then always asked again. A privileged
  user without a device must set up a new one at the next login.

Checked 2026-12-13 against Keycloak 26.8.2 in a browser: member and privileged user, each with and without TOTP; link opened in the same
tab, a new tab, another browser, twice and after a restart of Keycloak; started from the app and from the account console.

## Realm baseline and `check-realm.sh`

`check-realm.sh` reads a realm and prints one `PASS` or `FAIL` line per check. It changes nothing, prints no secrets and
exits with 1 if any check failed (2 if the realm cannot be read), so it fits into a scheduled job or a deployment step:

```sh
KC_URL=https://login.example.org KC_REALM=myrealm KC_TOKEN=<admin access token> deploy/keycloak/check-realm.sh
```

The token only needs read access (`view-realm`, `view-clients`, `view-users`, `view-events` of `realm-management`).
It uses the same REST calls as `configure-mfa.sh` (the `kcadm` commands are wrappers of the same admin API) and needs
`curl` and `python3`. It also runs in Git Bash on Windows, where Python ends its lines with CRLF.

| Check | Baseline |
|---|---|
| Direct access grants | off on every public client (also `admin-cli`: the password grant bypasses the browser flow and with it the second factor) |
| Implicit flow | off on every client |
| Redirect URIs | no `*` or wildcard in scheme or host, no plain `http` except localhost, no wildcard web origin; a trailing `/*` is reported as `INFO` only. Checked for the app's clients, not for Keycloak's own |
| PKCE | `S256` on public clients with the standard flow |
| Brute force | on, temporary lockout (no permanent lockout), at most 10 failures, maximum wait of at least 300 s |
| Password policy | `length(12)` or more and `notUsername` (`MIN_PASSWORD_LENGTH`) |
| Refresh tokens | rotation on (`revokeRefreshToken`), reuse 0 |
| Lifetimes | access token at most 900 s, SSO idle at most 3600 s, SSO max at most 43200 s (`MAX_ACCESS_TOKEN_SECONDS`, `MAX_SSO_IDLE_SECONDS`, `MAX_SSO_MAX_SECONDS`) |
| Events | login events and admin events on |
| `sslRequired` | `external` or `all` |
| MFA | realm browser flow is `browser-mfa` or `browser-mfa-level` with the same structure that `configure-mfa.sh` builds, every privileged role covered by `mfa-pflicht`, **no client overrides the browser flow** |
| Second factor in the token | only if `browser-mfa-level` is bound: the level depends on an entered TOTP code and lasts as long as the session, only level 2 is called `mfa`, the app's clients have the scope `acr`, the account console asks for a new login before TOTP changes. Without this flow it is an `INFO` line; `REQUIRE_LEVEL=1` makes it a `FAIL` (use it once the API runs with `Enforce`) |
| Service accounts | confidential, no direct grants, no standard flow, only `realm-management` / `manage-users` and no realm role besides the default roles |
| Password reset | off, or on with a flow that forces a new login after the reset, has no "Reset OTP" step and excludes privileged users without TOTP (see [Password reset](#password-reset)) |
| Registration | self-registration off, duplicate emails off |

Realm settings behind the baseline (admin console, *Realm settings*): *Security defenses*, *Brute force detection*
(*Temporary lockout*); *Authentication → Policies → Password policy*; *Tokens* (*Revoke refresh token* on); *Sessions*;
*Events* (*Save events*, *Admin events*). Keep *Include representation* for admin events off: it would write
secrets of changed objects to the log.

The dev realm (`deploy/dev/realm-musterverein.json`) follows the baseline except for the password length: the dev users
have the password `dev-only` (8 characters) and Keycloak validates passwords of imported users against the policy, so
the dev realm uses `length(8)`. Run the check against a dev Keycloak with `MIN_PASSWORD_LENGTH=8`, after
`configure-mfa.sh`, `configure-reset.sh` and, to try `Auth__SecondFactor`, `configure-level.sh` (the flows are not part of the import; *Forgot password* is off there). The dev realm no longer allows the password grant for
`vereinsmeier-web` or `admin-cli`. Scripts that fetched tokens of dev users with the password grant must use the
authorization code flow with PKCE, or a confidential dev client of their own.

Checked 2026-12-12 against a fresh Keycloak 26.8.2 (dev realm plus `configure-mfa.sh`): all checks `PASS`. Each of 17
deliberate misconfigurations produced a `FAIL` for the matching check and only for it: direct grants on the public client,
implicit flow, wildcard host in a redirect URI, PKCE method `plain`, brute force off, permanent lockout, empty password
policy, refresh rotation off, 24 h access token, events off, `sslRequired` none, registration on, flow `browser` bound,
client flow override, OTP form of the MFA subflow disabled, `realm-admin` on the invitation account, `kassier` not
covered by `mfa-pflicht`.

## Login invitations (service client)

After an admission the app creates the login account and lets Keycloak send the mail for setting the password
(ADR 0008). It uses a confidential client with the single permission `manage-users`. Self-registration stays off.
The dev realm already contains the client `vereinsmeier-invitations` (secret `dev-only`), the Mailpit SMTP settings
and the settings of steps 3 and 4. Steps for a production realm (admin console, realm selected):

1. *Clients → Create client*: ID e.g. `vereinsmeier-invitations`, *Client authentication* on, *Standard flow* and
   *Direct access grants* off, *Service accounts roles* on. Copy the secret from *Credentials*.
2. *Service accounts roles → Assign role → Filter by clients*: `realm-management` / `manage-users`. Nothing else:
   the app reads the role `mitglied` through the user's own role list, so `view-realm` and `realm-admin` are not needed.
3. Same client, *Client scopes → Add client scope*: `kc-admin-api` as *Default*. Since 26.8.2 the admin API answers 401 to
   tokens without this scope. Keycloak creates the scope itself, also during an upgrade, but assigns it only to its own clients.
4. *Realm settings → General → Unmanaged attributes*: "Only administrators can write". The app marks its accounts with
   the attribute `vereinsmeierMemberId`. Without this setting Keycloak drops the mark; an invitation that breaks off
   right after the account was created is then reported as "address already has an account" instead of being continued.
5. *Realm settings → Login*: *User registration* off, *Duplicate emails* off.
6. *Realm settings → Email*: working SMTP settings ("Test connection"). With *Enable StartTLS* on, the mail server must
   offer STARTTLS; since 26.8.1 Keycloak no longer falls back to an unencrypted connection. The invitation is valid for 7 days.
7. Set on the API and the worker container, the secret from a secret store and never in a file of the repository:

   | Variable | Example |
   |---|---|
   | `Identity__BaseUrl` | `https://login.example.org` or the internal address, without `/realms/…` |
   | `Identity__Realm` | `myrealm` |
   | `Identity__ClientId` | `vereinsmeier-invitations` |
   | `Identity__ClientSecret` | – |
   | `Identity__AppClientId` | `vereinsmeier-web` (optional): adds a link back to the app after the password setup; `PublicUrl` must be a valid redirect URI of this client |

   With an internal address Keycloak needs a fixed public URL (`KC_HOSTNAME`), otherwise the links in the mails point
   to the internal address. The app follows no redirects.

Treat the secret like an administrator password: `manage-users` can change every account and role assignment of the realm
except those of realm administrators, and this setup uses no narrower permission. Rotate it under *Credentials → Regenerate*.

If one of the variables is missing, the app logs it once at the start, shows the login as "Unavailable" and everything
else works. Local development: `Identity__BaseUrl=http://localhost:8180 Identity__Realm=musterverein
Identity__ClientId=vereinsmeier-invitations Identity__ClientSecret=dev-only Identity__AppClientId=vereinsmeier-web dotnet run --project src/Vereinsmeier.Api`.
A dev realm that was imported earlier must be imported again (recreate the Keycloak container).

Checked 2026-12-12 against Keycloak 26.8.2: account with the role `mitglied`, both parts of the mail, password setup,
link back to the app and login; also an invitation sent by 26.0.8 and opened after the upgrade.

## Upgrading from 26.0

The first start of the new version migrates the database. **This cannot be undone**: the only way back is the backup.
An old version still starts on the migrated database without an error message, but that is not supported; never do it.

1. Update the theme first if the deployment uses its own copy. It works with 26.0 and 26.8. Replace the container
   afterwards instead of restarting it: Keycloak keeps compressed copies of the theme files in `data/tmp`.
2. Check the mail server for STARTTLS (step 6 above).
3. Stop **all** Keycloak instances. A rolling upgrade from 26.0 is not possible.
4. Back up the Keycloak database, e.g. `pg_dump -Fc`, and test that the backup can be restored. PostgreSQL 14 or later.
5. Start 26.8.2 with one instance and wait for `/health/ready` on the management port. With `KC_HEALTH_ENABLED=true` the
   log says "started" and the ports are open before the migration is done; until then requests get 503. Liveness probes
   must not stop the container during the migration.
6. Assign the client scope `kc-admin-api` to the invitation client (step 3 above) and to every other own client that
   calls the admin API. Until then the app cannot send invitations ("find account: HTTP 401" in its log).
7. Check login, TOTP, password reset and one invitation.

`configure-mfa.sh` does not need to run again; the migration leaves the flow `browser-mfa` as it is. Keycloak logs a
warning that "Full scope allowed" is deprecated for the two clients of the app; it has no effect yet.

Checked 2026-12-12 with PostgreSQL 17, from 26.0.8 to 26.8.2: realm settings, clients, roles, users, passwords, TOTP and
attributes were unchanged; a password, a TOTP device and an invitation from before the upgrade still worked. Going back by
restoring the backup worked as well.

## Club theme (login and mails)

`themes/vereinsmeier/` is a generic theme for Keycloak 26 (login based on `keycloak.v2`, HTML mails based
on `base`). It carries no club data; each deployment supplies its own. The values come from the one branding
directory of the club (the directory with `config.json`, see "Web app branding" below), not from hand-written files:

1. Mount the theme to `/opt/keycloak/themes/vereinsmeier` (read-only).
2. Create the club files from the branding directory:

   ```sh
   python3 deploy/branding/login-theme.py /path/to/branding --out /path/to/login/club \
     --env-file /path/to/login/vm-theme.env --app-url https://app.example.org
   ```

   This writes `club.css` (colours, font, logo, emblem; every variable, with the neutral value where the club has none), `club.js` (imprint and privacy links), copies of the logo and font files
   and the `VM_THEME_*` values for the mails. It needs only Python 3, is safe to run again (files are written only when
   they change; `--prune` removes files that the directory no longer has) and leaves out values that are not plain colours,
   fonts or `http(s)` addresses. Font files must be referenced relative to their stylesheet (`url("Inter.woff2")`),
   because the login pages read them from another path than the web app.
3. Mount `/path/to/login/club` over `/opt/keycloak/themes/vereinsmeier/login/resources/club` (read-only) and give the
   container the file as environment (`env_file:` in compose; use `--env-format shell` for a shell or other tools):
   `VM_THEME_CLUB_NAME`, `VM_THEME_BRAND`, `VM_THEME_ACCENT`, `VM_THEME_LOGO_URL` and `VM_THEME_EMBLEM_URL` (absolute URLs of the
   two images, from `--app-url`; mail clients load them from there), `VM_THEME_IMPRINT_URL`, `VM_THEME_PRIVACY_URL`, `VM_THEME_APP_URL`.
4. In the realm set *Login theme* and *Email theme* to `vereinsmeier` (`loginTheme`, `emailTheme`) and *Display name*
   to the club name. Authenticator apps show the display name next to the TOTP entry (the realm name otherwise).

The login pages and the mails show logo, club name and emblem in one row (logo left, name in the middle, emblem
right; each only if the club has it; decorative images, the name is text). Use PNG or JPEG for both images.

**Browser cache.** Keycloak serves theme files with `Cache-Control: max-age=2592000` (30 days) under `/resources/<tag>/`,
and the tag changes only with the Keycloak version. So every address of a file of this theme carries a hash of the content:
the script writes `VM_THEME_VERSION` into the env file, and `theme.properties` appends `?v=${env.VM_THEME_VERSION:0}` to its own
`styles` and `scripts` (`css/vereinsmeier.css`, `club/club.css`, `js/light.js`, `club/club.js`, `js/legal.js`, `js/sending.js`). Inside
`club.css` the logo, the emblem and `fonts.css` get `?v=` with the hash of their file, and so do the `url(...)` references in
a copied stylesheet (the fonts). The version covers the generated and copied files and the theme's own css, js and
`theme.properties` (`--theme-dir`, default: this repository's theme); `css/styles.css` comes from the parent theme and follows the
Keycloak version. After a change of colour, logo or font, or after an update of the theme, run the script, restart Keycloak
(the env file changes) and the next page load shows the change without clearing any cache. **The env file is therefore
required** (`--env-file`, passed to the Keycloak container), also if you use no mails. A theme that runs without the variable
uses `?v=0` and keeps the 30 days of the old behaviour. `--check` also fails when the theme was updated but the script was not
run again, because the expected `VM_THEME_VERSION` differs. Checked with Keycloak 26.8.2 with the cache times of a production start (`start-dev` switches caching off; the check sets `KC_SPI_THEME__STATIC_MAX_AGE=2592000`, `KC_SPI_THEME__CACHE_THEMES=true`) in one browser profile: a changed
colour appeared on the next visit without clearing the cache.

When the branding directory changes, run the script again and restart Keycloak (theme files are cached).
To notice that the login has fallen behind, run the same command with `--check` in the deployment: it changes nothing,
lists what is missing or different and ends with exit code 1.

Without a club directory the neutral defaults in `login/resources/club/` apply.

Checked 2026-12-12 against Keycloak 26.8.2 at 360 px and 1280 px width: login page with logo, accent colour and
imprint/privacy links, password reset, password setup, TOTP setup and login, error page; invitation and reset mail with
header colour, club name and footer links.

## Web app branding

The web app reads its branding from `config.json` (mounted per club):

```json
{
  "clubName": "…",
  "branding": {
    "logo": "/club/logo.png",
    "emblem": "/club/emblem.png",
    "stylesheet": "/club/fonts.css",
    "fontFamily": "Inter, system-ui, sans-serif",
    "colors": { "brand": "#…", "brandDark": "#…", "brandInk": "#fff", "accent": "#…", "accentInk": "#…",
                "bg": "#…", "ink": "#…", "muted": "#…" }
  },
  "imprintUrl": "https://…",
  "privacyUrl": "https://…"
}
```

Logo, emblem, favicon and stylesheet must be served by the web app itself (the CSP allows no images or styles from other origins).
The simplest way is the one branding directory of the club, mounted to `/usr/share/nginx/html/club/`:

- The app reads `/club/config.json` first; where the directory has none (the web server answers 404), it takes the `config.json` next to `index.html`
  (the older way, one mounted file). `"logo": "/club/logo.png"` and `"emblem": "/club/emblem.png"` name files of the same directory.
- Header, start page, public application form and the other public pages show logo, club name and emblem as one group
  (larger and centred on the public pages). At 360 px the images shrink first; the name is never cut.
- Favicon: `branding.favicon`, otherwise the emblem, otherwise the logo. It is set when the configuration is read, a
  moment after the first paint; until then the neutral icon shows.
- `index.html` carries the neutral title "Vereinsverwaltung" until the configuration is read; then the title becomes
  "<clubName> · Vereinsverwaltung" and the theme colour becomes `colors.brand`. The product name is not shown to users.

Without `branding` the app uses a neutral default theme. Logo and emblem must be PNG or JPEG (WEBP and SVG
work in the web app but not in PDFs). Recommended 1024 px (logo: square, emblem: 1024 px high); the settings page warns below
256 px, which is what a sharp PDF header and a high-resolution screen need.

The web server answers every file with `Cross-Origin-Resource-Policy: same-origin`, except files below `/club/`, which get
`cross-origin`. The reason: the mails of the identity provider load logo and emblem (`VM_THEME_LOGO_URL`,
`VM_THEME_EMBLEM_URL`, e.g. `https://app.example.org/club/logo.png`) in the browser of a webmail client, which is another
origin. So the images for the mails must be below `/club/`, which the branding directory is; a file anywhere else is not shown
in mails. A missing file below `/club/` answers 404.

## PDF and mail branding

PDFs (fee notice, reminders and every other document built with `DocumentBranding`) and the HTML part of every mail take logo and primary colour
from the same branding directory when the API has it:

- `Club__BrandingPath`: the branding directory mounted into the API container (read-only). The images are the files named by
  `branding.logo` and `branding.emblem` (resolved inside the directory; paths that leave it, URLs and links to the outside are refused), the
  primary colour is `branding.colors.brand`. If the saved club name is still the neutral default, `clubName` is used; the
  `privacyUrl` fills the privacy link of the application form until one is saved in the settings.
- `Club__LogoPath` (path to a logo file), `Club__EmblemPath` and `Club__PrimaryColor` (hex colour such as `#1d4ed8`) still work and win when
  set, so existing installations do not change. Prefer `Club__BrandingPath` for new ones.
- Logo: PNG with 8 bits per channel (RGB, RGBA or palette) or JPEG, ideally the same square source as for the web app.
  16-bit PNG and SVG are not supported by the PDF library; then the PDFs fall back to the header without logo.
- The sender name of mails is `Mail__FromName`, or the club name if that is empty.

In PDFs the header has logo left, club name centred and emblem right on every page. Mails carry both as inline images in one row; an image above 200 KB is left out of mails (the club name stays readable; the settings page says so), so keep them small.

Missing, unreadable or invalid values never break a PDF or a mail; the header then shows the club name in dark grey.
The problem is logged once at start (`Branding: ...`) and shown on the settings page ("Erscheinungsbild").

The login is always light: `js/light.js` removes the PatternFly dark mode that keycloak.v2 turns on for browsers set to dark (Keycloak 26.0 has no switch for it; 26.8 also reads `darkMode=false` from `theme.properties`). A club that mounts its own copy of the theme must take `js/light.js` along.
