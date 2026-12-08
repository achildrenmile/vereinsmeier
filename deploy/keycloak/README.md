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
