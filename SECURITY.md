# Security

Please report vulnerabilities privately through GitHub: **Security → Report a vulnerability**
in this repository. Do not open a public issue.

What the project does by default:

- Login only through an OIDC provider (Keycloak); privileged roles need TOTP
  (`deploy/keycloak/configure-mfa.sh`).
- Role-based authorization on every API group; auditors are read-only.
- Hash-chained audit log for all changes (`GET /api/audit/verify`).
- Rate limits per user/IP; on the public application form a stricter limit, a honeypot, a self-hosted
  proof-of-work challenge and double opt-in. Set `RateLimit:TrustedProxies`, so that only the own reverse proxy can
  name the client address.
- Size limits for every request; uploaded receipts get their type from the content, and text recognition works in
  separate processes with limits for time, memory and picture size.
- Receipt mails only from listed senders; with `Mail:ReceiptAuthServId` only if the own mail server confirmed the sender.
- Security headers (CSP, HSTS, frame denial, nosniff) on the web app and the API.
- Containers run as non-root with a read-only root filesystem.
- CI: tests, CodeQL, Trivy image scan, gitleaks, Dependabot, actionlint and zizmor for the workflows, NuGet vulnerability
  audit, denied licences (AGPL, SSPL) for new dependencies. Base images, actions and the scanner image are pinned by
  digest or commit SHA.
- A test fails if an `/api` endpoint has neither an authorization policy nor an entry on the reviewed exception list.
- Keycloak: `deploy/keycloak/check-realm.sh` checks the realm against the baseline (no password grant, PKCE, brute
  force protection, token rotation, events, enforced second factor).

Operators: [docs/operations/hardening.md](docs/operations/hardening.md) and
[docs/operations/emergency-plan.md](docs/operations/emergency-plan.md).
