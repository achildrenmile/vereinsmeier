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
   `VM_THEME_PRIVACY_URL`.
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

## PDF branding

PDFs (fee notice, reminders and every other document built with `DocumentBranding`) take logo and primary colour
from the API configuration, not from `config.json`:

- `Club__LogoPath`: path to the logo file mounted into the API container (read-only), e.g. `/club/logo.png`.
  PNG with 8 bits per channel (RGB, RGBA or palette) or JPEG, ideally the same square source as for the web app.
  16-bit PNG and SVG are not supported by the PDF library; then the PDFs fall back to the header without logo.
- `Club__PrimaryColor`: hex colour such as `#1d4ed8` for the club name, the header rule and titles.

Missing, unreadable or invalid values never break a PDF; the header then shows the club name in dark grey.

The login is always light: `js/light.js` removes the PatternFly dark mode that keycloak.v2 turns on for browsers set to dark (Keycloak 26.0 has no switch for it; newer versions also read `darkMode=false` from `theme.properties`). A club that mounts its own copy of the theme must take `js/light.js` along.
