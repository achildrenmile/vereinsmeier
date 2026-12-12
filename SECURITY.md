# Security

Please report vulnerabilities privately through GitHub: **Security → Report a vulnerability**
in this repository. Do not open a public issue.

What the project does by default:

- Login only through an OIDC provider (Keycloak); privileged roles need TOTP
  (`deploy/keycloak/configure-mfa.sh`).
- Role-based authorization on every API group; auditors are read-only.
- Hash-chained audit log for all changes (`GET /api/audit/verify`).
- Rate limits per user/IP; on the public application form a stricter limit, a honeypot, a self-hosted
  proof-of-work challenge and double opt-in.
- Security headers (CSP, HSTS, frame denial, nosniff) on the web app and the API.
- Containers run as non-root with a read-only root filesystem.
- CI: tests, CodeQL, Trivy image scan, gitleaks, Dependabot.
