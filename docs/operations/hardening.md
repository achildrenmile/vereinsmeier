# Hardening checklist for operators

Generic checklist for anyone who runs vereinsmeier. It describes what to set up around the images; the application
itself ships the headers, limits and role checks. Work through it before the first real data goes in and once a year.
Tick every line or write down why it does not apply.

## 1. Network

- [ ] Only the reverse proxy / ingress is reachable from the internet, and only on 443 (80 only to redirect). TLS 1.2 or
      later, certificates renewed automatically.
- [ ] The API (8080), the web container (8080), the database (5432), the Keycloak management port (9000) and the mail
      server are **not** reachable from outside the cluster or host.
- [ ] Default deny between the workloads (e.g. Kubernetes `NetworkPolicy`, or separate Docker networks). Allowed:
      web to nothing; ingress to web, API and Keycloak; API to database, Keycloak and mail server; worker to database,
      Keycloak, mail and IMAP; Keycloak to its database and mail server.
- [ ] Outbound traffic of the API and the worker is limited to those targets (no general internet access).
- [ ] The Keycloak admin console (`/admin`, realm `master`) is reachable only from an admin network or by VPN, not
      through the public host name. Block `/admin` and `/realms/master` on the public proxy.
- [ ] `/metrics` and `/health` of Keycloak (management port) are not routed publicly.
- [ ] The proxy sets a request body limit and timeouts that are not larger than the application's own limits.
- [ ] `RateLimit:TrustedProxies` names the address or network from which the proxy connects to the API, and the proxy
      passes on `CF-Connecting-IP` only as set by the CDN.
- [ ] `Mail:ReceiptAuthServId` is set to the name in the `Authentication-Results` header of the own mail server (ADR 0004).

## 2. Database: separate roles for migration and operation

The migration needs DDL rights; the running application does not. Use two roles so that a SQL injection or a stolen
runtime secret cannot change the schema or the audit trail. Replace names and passwords; the passwords come from the
secret store, not from this file.

> **DRAFT, NOT TESTED.** The SQL below is a sketch of the intended design. It has not been run against this
> application's schema and must not be used as it is. A tested version will replace it. Until then test every statement
> on a copy of the database: the application must start, a smoke test must pass and `GET /api/audit/verify` must stay valid.

```sql
-- as the database owner / superuser
CREATE ROLE vm_migrator LOGIN PASSWORD :'migrator_password';
CREATE ROLE vm_app      LOGIN PASSWORD :'app_password';

CREATE DATABASE vereinsmeier OWNER vm_migrator;
REVOKE ALL ON DATABASE vereinsmeier FROM PUBLIC;
GRANT CONNECT ON DATABASE vereinsmeier TO vm_app;

\c vereinsmeier
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO vm_app;

-- objects the migrator creates from now on are usable by the app
ALTER DEFAULT PRIVILEGES FOR ROLE vm_migrator IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO vm_app;
ALTER DEFAULT PRIVILEGES FOR ROLE vm_migrator IN SCHEMA public
  GRANT USAGE, SELECT ON SEQUENCES TO vm_app;
```

- [ ] The migration runs as `vm_migrator` in its own short-lived job (`VM_ROLE=migrate`), the API and the worker
      run as `vm_app` (`ConnectionStrings__Db`). Never give the running application the migration credentials.
- [ ] After a migration check that the app role has the rights it needs: the application must start and a smoke test
      must pass (draft, see above). Revoke `UPDATE`/`DELETE` on the audit table if the migration of your version allows it
      (`REVOKE UPDATE, DELETE, TRUNCATE ON <audit table> FROM vm_app`), and test again; the audit chain
      (`GET /api/audit/verify`) must stay valid.
- [ ] `vm_app` is neither superuser nor `CREATEDB`/`CREATEROLE`; `pg_hba.conf` allows only the application network and
      requires TLS (`hostssl`) when the database is not on the same host.
- [ ] Keycloak has its own database and its own role; it never shares a role with the application.

## 3. Containers and pods

Both images run as non-root. Enforce it in the deployment as well:

```yaml
# pod level
securityContext:
  runAsNonRoot: true
  seccompProfile: { type: RuntimeDefault }
  fsGroup: 1654                      # API; the web image runs as 101
automountServiceAccountToken: false
# container level
securityContext:
  allowPrivilegeEscalation: false
  readOnlyRootFilesystem: true
  capabilities: { drop: [ALL] }
resources:
  requests: { cpu: 100m, memory: 256Mi }
  limits:   { memory: 1Gi }
```

- [ ] API: writable `emptyDir` on `/tmp` (OCR temporary files); the file store (receipts, photos) is a separate volume.
- [ ] API and worker: PDF receipts are read in extra processes of up to 384 MB each. With the memory limit above set
      `Receipts:Ocr:MaxParallel` to 1, or raise the limit.
- [ ] Web: writable `emptyDir` on `/tmp` (rendered nginx configuration); `config.json` is mounted read-only.
- [ ] Namespace enforces the Pod Security Standard `restricted`.
- [ ] Images are referenced by digest, not by tag. Pull from a registry you control; verify the signature and the
      provenance of your own builds before they are admitted (see the supply chain section).
- [ ] No `privileged`, no `hostPath`, no `hostNetwork`.

## 4. Secrets as files

- [ ] No secret in the image, in a Git repository, in a compose file or in a plain environment variable that shows up in
      `docker inspect` / `kubectl describe`. Mount secrets as files (read-only, mode 0400, owner = container user) from
      a secret store, or inject them at start from the store.
- [ ] The API takes its secrets from environment variables (`ConnectionStrings__Db`, `Identity__ClientSecret`, ...). Let your
      platform fill them from the mounted files when the container starts, and make sure the values are not printed in logs.
- [ ] Keycloak: database password and admin password from files (`KC_DB_PASSWORD_FILE`-style mechanisms of your
      platform) and a bootstrap admin that is replaced by a personal admin account with MFA, then removed.
- [ ] Access to the secret store is limited to the deployment pipeline and the named operators, and is logged.

### Rotation

| Secret | Where it is used | Rotate | How |
|---|---|---|---|
| Database password `vm_app` | API, worker | every 12 months and after any suspicion | set the new password in the database and the store, restart API and worker one after the other |
| Database password `vm_migrator` | migration job | every 12 months | change role password and the job's secret |
| Invitation client secret | API, worker, Keycloak client | every 12 months and when an administrator leaves | *Credentials → Regenerate* in Keycloak, update the secret, restart |
| Keycloak admin accounts | Keycloak | on role change; MFA on every account | personal accounts, no shared account |
| Keycloak database password | Keycloak | every 12 months | change in the database and the store, restart Keycloak |
| SMTP / IMAP passwords | Keycloak, API, worker | every 12 months | change at the provider, update the store, restart |
| Realm signing keys | Keycloak (tokens) | every 12 to 24 months | add a new key provider, make it active, remove the old one after the longest session |
| TLS certificates | proxy | automatically, check monitoring | the renewal job must alert when it fails |
| Backup encryption key | backup job | every 24 months, and keep old keys until the last backup made with them has expired | see section 5 |
| Registry / pipeline credentials | CI/CD | every 12 months, prefer short-lived tokens | |

Write the date of the last rotation next to each line in your own copy of this table.

## 5. Backups

- [ ] Back up **together**: the application database, the file store (receipts, photos, uploaded documents), and
      Keycloak (its database; the realm export is not a substitute because it does not carry users' credentials).
      A restored database without the matching files, or without Keycloak, is useless.
- [ ] Backups are encrypted before they leave the host (e.g. `age`, `gpg` or the encryption of the backup tool) with a
      key that is **not** stored with the backups. A copy of the key sits with a second person, on paper or in a
      second store.
- [ ] At least one copy is off-site and not writable by the backup job after upload (versioning or object lock), so
      that ransomware on the server cannot delete it.
- [ ] Retention is written down and follows the data protection rules of the club (a deleted person must be gone from
      backups after the retention period at the latest; the application's retention job does not touch backups).
- [ ] The backup job reports success and failure; no report for 36 hours raises an alert.
- [ ] **Restore test** at least twice a year and after every major upgrade: restore into an empty, isolated environment,
      start the application and Keycloak, log in, open a member, a receipt file and a PDF, and run
      `GET /api/audit/verify`. Write down date, duration and result. A backup that was never restored is not a backup.

## 6. Logs and alerts

- [ ] Logs from the proxy, web, API, worker and Keycloak go to one place outside the containers, with a retention of at
      least 90 days, readable only by the operators.
- [ ] Logs hold no passwords, tokens or full personal records. Check this once after each upgrade by searching for
      `Authorization`, `password`, `token`.
- [ ] Keycloak login events and admin events are on (the baseline checks this) and are shipped or exported.
- [ ] Alerts, delivered to a mailbox or channel that somebody reads:
  - many failed logins or lockouts for one account or from one address;
  - a login of a privileged role from a new country or outside usual hours;
  - any change to a realm, client, flow or role in Keycloak (admin events);
  - rising counts of HTTP 401, 403, 429 and 5xx at the proxy;
  - `GET /api/audit/verify` not valid (run it daily from a monitor with a service token);
  - a backup that is missing or failed, a certificate that expires within 14 days, a disk above 80 %;
  - a container restarting repeatedly, an image that differs from the approved digest.
- [ ] The people who receive alerts know what to do: see [emergency-plan.md](emergency-plan.md).

## 7. Keycloak realm baseline

- [ ] `deploy/keycloak/check-realm.sh` passes against the production realm (see
      [deploy/keycloak/README.md](../../deploy/keycloak/README.md)). Run it after every change of the realm and from a
      scheduled job; alert on exit code 1.
- [ ] Keycloak runs a supported version, updated within one month of a security release.
- [ ] Production uses a real hostname and TLS (`start`, not `start-dev`), `KC_HOSTNAME` is fixed, the management
      interface is separate and not public.

## 8. Supply chain: what the image builder does

The repository pins its base images and actions by digest and checks dependencies in CI. Images for a real deployment
are normally built outside of this repository. The builder must:

- [ ] Build from a tagged commit with a clean checkout, and use the digests in the Dockerfiles as they are.
- [ ] Build with BuildKit and attach provenance and an SBOM to the image:
      `docker buildx build --provenance=mode=max --sbom=true --push -t <registry>/<name>@...`
      (or the equivalent of the build system in use).
- [ ] Sign the pushed image by digest (e.g. `cosign sign <registry>/<name>@sha256:...`) and verify the signature in the
      cluster admission policy before a pod starts.
- [ ] Scan the pushed image (e.g. Trivy) and keep the report with the release; fail on fixable HIGH and CRITICAL findings.
- [ ] Store the SBOM and the provenance with the release for as long as the version may run.
- [ ] Deploy by digest and keep the previous digest for a rollback.
- [ ] Rebuild at least monthly, also without code changes, to pick up base image fixes.

## 9. Admin hygiene

- [ ] Every account with a privileged role (see `configure-mfa.sh`) has TOTP; the number of administrators is small.
- [ ] People who leave the board lose their roles on the day of the resolution; check the role list every six months.
- [ ] A person who can change the database or the secrets is not the only person who can restore the system:
      at least two named persons can restore (emergency plan).
