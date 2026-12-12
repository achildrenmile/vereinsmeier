# Keycloak setup for vereinsmeier

1. Import a realm with the roles `praesident`, `vizepraesident`, `kassier`, `rechnungspruefer`,
   `mitglied`, `admin` and a public client (PKCE S256) whose access tokens carry the audience
   `vereinsmeier-api` (see `deploy/dev/realm-musterverein.json` for a minimal example).
2. Run `configure-mfa.sh` against the realm. It enforces TOTP for every user holding a privileged
   role (setup is forced at the first login) and leaves plain members with password login.

Checked 2026-12-08 against Keycloak 26.0: a Kassier without TOTP is sent to the authenticator
setup; a member without a privileged role signs in with the password only.

The API can additionally require `amr` to contain `otp` (`Auth:RequireMfa=true`), but Keycloak 26
does not emit an `otp` value for its OTP form, so this stays off.

## Login invitations (service client)

After an admission the app creates the login account and lets Keycloak send the mail for setting the password
(ADR 0008). It uses a confidential client with the single permission `manage-users`. Self-registration stays off.
The dev realm already contains the client `vereinsmeier-invitations` (secret `dev-only`), the Mailpit SMTP settings
and the attribute policy of step 3. Steps for a production realm (admin console, realm selected):

1. *Clients → Create client*: ID e.g. `vereinsmeier-invitations`, *Client authentication* on, *Standard flow* and
   *Direct access grants* off, *Service accounts roles* on. Copy the secret from *Credentials*.
2. *Service accounts roles → Assign role → Filter by clients*: `realm-management` / `manage-users`. Nothing else:
   the app reads the role `mitglied` through the user's own role list, so `view-realm` and `realm-admin` are not needed.
3. *Realm settings → General → Unmanaged attributes*: "Only administrators can write". The app marks its accounts with
   the attribute `vereinsmeierMemberId`. Without this setting Keycloak drops the mark; an invitation that breaks off
   right after the account was created is then reported as "address already has an account" instead of being continued.
4. *Realm settings → Login*: *User registration* off, *Duplicate emails* off.
5. *Realm settings → Email*: working SMTP settings ("Test connection"). The invitation is valid for 7 days.
6. Set on the API and the worker container, the secret from a secret store and never in a file of the repository:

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
except those of realm administrators, and Keycloak 26.0 has no supported narrower permission. Rotate it under *Credentials → Regenerate*.

If one of the variables is missing, the app logs it once at the start, shows the login as "Unavailable" and everything
else works. Local development: `Identity__BaseUrl=http://localhost:8180 Identity__Realm=musterverein
Identity__ClientId=vereinsmeier-invitations Identity__ClientSecret=dev-only Identity__AppClientId=vereinsmeier-web dotnet run --project src/Vereinsmeier.Api`.
A dev realm that was imported earlier must be imported again (recreate the Keycloak container).

Checked 2026-12-12 against Keycloak 26.0.8 with the dev realm: account with the role `mitglied`, mail, password setup,
login and access to the own member data; an existing account with the same address stayed unchanged.

## Club theme (login and mails)

`themes/vereinsmeier/` is a generic theme for Keycloak 26 (login based on `keycloak.v2`, HTML mails based
on `base`). It carries no club data; each deployment supplies its own:

1. Mount the theme to `/opt/keycloak/themes/vereinsmeier` (read-only).
2. Mount a directory over `/opt/keycloak/themes/vereinsmeier/login/resources/club` with
   - `club.css`: the `--club-*` variables (see the default file). Logo as `--club-logo: url("../club/logo.png");
     --club-logo-display: block;`, fonts as `@font-face` with files in the same directory.
   - `club.js`: `window.vereinsmeierClub = { imprintUrl: "https://…", privacyUrl: "https://…" };`
   - `logo.png` (square, at least 1024 × 1024 px, or SVG) and font files.
3. Set environment variables for the mails: `VM_THEME_CLUB_NAME`, `VM_THEME_BRAND`, `VM_THEME_ACCENT`,
   `VM_THEME_LOGO_URL` (absolute https URL, e.g. the logo served by the web app), `VM_THEME_IMPRINT_URL`,
   `VM_THEME_PRIVACY_URL`, `VM_THEME_APP_URL` (address of the app, shown in the invitation mail).
4. In the realm set *Login theme* and *Email theme* to `vereinsmeier` (`loginTheme`, `emailTheme`).

Checked 2026-12-11 against Keycloak 26.0: login page in club colours with logo and imprint/privacy links at
390 px and 1280 px width; the execute-actions mail renders with header colour, club name and footer links.

## Web app branding

The web app reads its branding from `config.json` (mounted per club):

```json
{
  "clubName": "…",
  "branding": {
    "logo": "/club/logo.png",
    "stylesheet": "/club/fonts.css",
    "fontFamily": "Inter, system-ui, sans-serif",
    "colors": { "brand": "#…", "brandDark": "#…", "brandInk": "#fff", "accent": "#…", "accentInk": "#…",
                "bg": "#…", "ink": "#…", "muted": "#…" }
  },
  "imprintUrl": "https://…",
  "privacyUrl": "https://…"
}
```

Logo, favicon and stylesheet must be served by the web app itself (mount them under `/usr/share/nginx/html/club/`);
the CSP allows no images or styles from other origins. Without `branding` the app uses a neutral default theme.

## PDF and mail branding

PDFs (fee notice, reminders and every other document built with `DocumentBranding`) and the HTML part of every mail take logo and primary colour
from the API configuration, not from `config.json`:

- `Club__LogoPath`: path to the logo file mounted into the API container (read-only), e.g. `/club/logo.png`.
  PNG with 8 bits per channel (RGB, RGBA or palette) or JPEG, ideally the same square source as for the web app.
  16-bit PNG and SVG are not supported by the PDF library; then the PDFs fall back to the header without logo.
- `Club__PrimaryColor`: hex colour such as `#1d4ed8` for the club name, the header rule and titles.

Mails carry the logo as an inline image, so a small file (below about 200 KB) keeps them light.

Missing, unreadable or invalid values never break a PDF or a mail; the header then shows the club name in dark grey.

The login is always light: `js/light.js` removes the PatternFly dark mode that keycloak.v2 turns on for browsers set to dark (Keycloak 26.0 has no switch for it; newer versions also read `darkMode=false` from `theme.properties`). A club that mounts its own copy of the theme must take `js/light.js` along.
