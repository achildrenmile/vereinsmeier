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
- [ ] Image recognition (UC-T-05, ADR 0017) is off until the Präsidium switches it on. If the club does not use it, leave
      `Recognition__ApiKey` unset. If it does: the key is a secret of the deployment (secret store, not the repo), and outbound
      traffic to the provider (`api.anthropic.com`, port 443) is allowed for the worker only, not for the API or other workloads.
- [ ] The Keycloak admin console (`/admin`, realm `master`) is reachable only from an admin network or by VPN, not
      through the public host name. Block `/admin` and `/realms/master` on the public proxy.
- [ ] `/metrics` and `/health` of Keycloak (management port) are not routed publicly.
- [ ] The proxy sets a request body limit and timeouts that are not larger than the application's own limits.
- [ ] `RateLimit:TrustedProxies` names the address or network from which the proxy connects to the API, and the proxy
      passes on `CF-Connecting-IP` only as set by the CDN.
- [ ] `Mail:ReceiptAuthServId` is set to the name in the `Authentication-Results` header of the own mail server (ADR 0004).

## 2. Database: one account to migrate, one to run

Two accounts, two rules: only the **owner account** changes the schema, and the running application can add entries to
the audit log but never change or delete them.

| Account | Used by | Rights |
|---|---|---|
| owner, e.g. `vereinsmeier` (the account that created the tables) | only `VM_ROLE=migrate` | owns database and tables |
| `vm_app` | API and worker | read and write the tables; audit log: read and add only; no DDL, no `TRUNCATE`, no migration history |

| Setting | Where | Meaning |
|---|---|---|
| `ConnectionStrings__Migrations` | migrate job or init container only | connection string of the owner account |
| `Db__AppRole` | migrate job or init container | name of the app account that receives the rights (name only, no password) |
| `ConnectionStrings__Db` | API and worker | connection string of `vm_app` |
| `Db__RequireLimitedAccount` | API and worker, default `false` | `true`: do not start with an account that could change the audit log or the schema, or if that cannot be checked |

Without these settings the application uses one account for everything, as before. It then logs one warning at start.

`VM_ROLE=migrate` applies the migrations, sets the rights of `vm_app` and exits. It sets exactly the rights in the table
above in one transaction, so it can run any number of times, and it includes the tables of new versions. It stops before
the migration if `vm_app` does not exist, is a superuser or is a member of the owner account, and it fails if `vm_app` has
wider rights from somewhere else. It needs no rights beyond those of the owner. There are no default privileges on purpose:
a new table stays closed until the command has run. It also takes the right to create objects in the schema from `PUBLIC`;
an account of another tool that creates objects there needs its own grant.

A separate command is used instead of a migration inside the running application, so that the password of the owner is not
in the container that answers requests. (For development, `Db__MigrateOnStart=true` together with
`ConnectionStrings__Migrations` migrates at start; the application then reports that it knows the owner account.)

Before it migrates, the command waits for a database that is not reachable yet (connection refused, timeout, name not
resolvable, PostgreSQL starting up, too many connections): it tries again with pauses of 1 to 5 seconds, logs one line per
attempt, and gives up after `Db__WaitSeconds` (default 60, `0` = try once). A wrong password, a missing right or an error
in a migration ends it at once, and a migration that has begun is never repeated. If it ends without success, the process
exits with code 1 and one log line with the reason; this also holds for `Db__MigrateOnStart`.

### Switching an existing installation

1. Update to a version with this feature and let it run as before. Check `GET /api/audit/verify`. Make a backup.
2. Create the account as a database administrator. `\password` asks for the password and sends only its hash, so it
   appears in no file, history or log:

   ```
   CREATE ROLE vm_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
   \password vm_app
   ```
3. Put the connection string of `vm_app` into the secret store as a secret of its own.
4. Run the migrate command once with the owner account. Nothing changes for the running application:

   ```yaml
   # Job, or an init container of the API and the worker
   env:
     - { name: VM_ROLE, value: migrate }
     - { name: Db__AppRole, value: vm_app }
     - name: ConnectionStrings__Migrations
       valueFrom: { secretKeyRef: { name: vereinsmeier-db-owner, key: connection } }
   ```

   It must end with exit code 0 and the line `Database migrated, rights of the account vm_app set`.
5. Switch `ConnectionStrings__Db` of the worker and the API to the secret of `vm_app` and remove `Db__MigrateOnStart` from
   both. They must not have the owner's secret. At start they log `The database account of the app is limited`.
6. Check: `GET /api/audit/verify` is valid, a change can be saved, a mail is sent, the daily jobs ran. The Präsidium sees
   the state on the page *Prüfung* after *Änderungsprotokoll prüfen*.
7. Set `Db__RequireLimitedAccount=true` for both.
8. Change the password of the owner account, because the application knew it until now.

From then on run the migrate command **before** every new version. A job is better than an init container: the secret of
the owner is then not part of the pods that run permanently. In Kubernetes the service account of these pods must not be
able to read secrets (`automountServiceAccountToken: false`).

### The way back

Set `ConnectionStrings__Db` back to the owner account, remove `Db__RequireLimitedAccount` and restart. No data and no schema
changes, and `vm_app` may stay. To switch again, start at step 4. A version without this feature ignores
`ConnectionStrings__Migrations` and sets no rights: before going back to such a version, do the way back first and give its
migrate command the owner account in `ConnectionStrings__Db`.

### Backup and restore

The whole procedure (what to back up, order, test script, restore steps, mails, erasures) is in [backup-restore.md](backup-restore.md). Short version for the two accounts:

- [ ] Back up with the owner account or with a separate read-only account (member of `pg_read_all_data`). `vm_app` cannot
      read the migration history, so `pg_dump` refuses to run with it.
- [ ] Accounts are not part of a dump. Restore: create the owner account and `vm_app` (step 2), create an empty
      database that belongs to the owner, restore as the owner without accounts and rights, then run the migrate command
      (step 4). Until then `vm_app` has no access:

      ```bash
      pg_dump    --format=custom --no-owner --no-privileges --file=backup.dump vereinsmeier
      pg_restore --exit-on-error --no-owner --no-privileges --dbname=vereinsmeier backup.dump
      ```

### Rules

- [ ] `vm_app` is used by the API and the worker only, is in no other role and owns nothing.
- [ ] Both connection strings use TLS when the database is not on the same host: `SSL Mode=VerifyFull;Root Certificate=<path of
      the CA file>`. `SSL Mode=Require` encrypts but does not check the server. `pg_hba.conf` allows only the application
      network and only `hostssl` with `scram-sha-256`.
- [ ] Keycloak has its own database and its own account; it never shares one with the application.
- [ ] The owner account can still change everything. Its use is limited to the migrate command, backup and restore, and is logged.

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

- [ ] API: writable `emptyDir` on `/tmp` (OCR temporary files); the file store (receipts, photos, paper archive scans) is a separate volume.
- [ ] Paper archive: the worker role runs the reading of scans (`Club:Archive`: limits for file, pages and batch, see ADR 0016). Scans are kept unchanged; they contain personal data of third parties, so back them up like receipts and restrict access to the Präsidium. Cutting a scan (anonymisation, retention, discarded pages) needs `pdftoppm` and `pdfinfo` (poppler-utils, called as separate programs; `Club:Archive:RenderCommand` and `InfoCommand`); without them no page can be removed and the open task shows. `prlimit` (util-linux) is required: without it no page is drawn. `Club:Archive:RenderMemoryMiB` (default 512) limits the address space of one run and has to stay below the memory limit of the container. The renderer works in `archive-work` below the file store.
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
| Database password of the owner account | migrate command, backup | every 12 months, and after switching to two accounts | change the password of the role and the secret of the job |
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
- [ ] The API checks the second factor itself: `Auth__SecondFactor=Enforce` (next part), and the scheduled `check-realm.sh` runs
      with `REQUIRE_LEVEL=1`.
- [ ] Production uses a real hostname and TLS (`start`, not `start-dev`), `KC_HOSTNAME` is fixed, the management
      interface is separate and not public.

### Switching on the check of the second factor

What the check does and which logins pass it: [deploy/keycloak/README.md](../../deploy/keycloak/README.md#second-factor-checked-by-the-api).

**Risk:** with `Enforce`, everybody with a function is refused if the tokens do not carry the level, for example because another
flow is bound. **Way back at any time: set `Auth__SecondFactor=Report` and restart the API.** This is an environment variable on
purpose: it needs no login to the app. Everybody can go on working at once, without a new login. Nothing in Keycloak has to be
changed. The admin console of the realm `master` does not depend on any of this.

1. Update API **and** web app to a version with this feature. Leave `Auth__SecondFactor` unset (`Off`). If `Auth__RequireMfa` is set,
   remove it. Nothing changes.
2. Set `Auth__SecondFactor=Report` on the API and restart it. The log shows `Second factor check of the API: Report` and then one
   `Second factor missing` line per account and hour. These are expected now, because the realm gives no level yet.
3. Make a backup of the Keycloak database. Keep an admin console session open. Run `configure-level.sh` with `DRY_RUN=1`, read the output,
   run it without, then `REQUIRE_LEVEL=1 check-realm.sh`. Nobody is signed out.
4. Sign out and in again with a privileged account of your own, with TOTP code, and open a page for this role. The log must
   get no new line for this account id: wait for more than one hour after its last line, or restart the API first, because the log repeats
   an account only once per hour.
5. Let everybody with a function sign in again, e.g. within one to two weeks, and watch the log. A line with `acr 0` or `acr 1` is an old login
   or a first login with TOTP setup. No line only proves something if the person really used the app: compare with the
   login events in Keycloak. Who still has no TOTP device should set it up now.
6. Set `Auth__SecondFactor=Enforce` and restart. Not on the day of a meeting or a fee run, and with somebody present who can do the way back.
   Test at once with your own account.
7. Add `REQUIRE_LEVEL=1` to the scheduled `check-realm.sh`.

People who are signed in at step 6 without the level see the notice *Bitte melde dich mit der Authenticator-App neu an* and the button
*Neu anmelden*. They enter password and code once and are back on the same page; input that was not saved is lost.
Who signed in with a code after step 3 notices nothing. Ending all sessions in Keycloak is not necessary.

With `Enforce` set, never bind another browser flow: first `Report`, then the flow. The same holds before a Keycloak upgrade or a
restore of the Keycloak database from before step 3: set `Report`, check a login, set `Enforce` again.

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

### Scheduled checks in this repository

Besides the checks on every change (`ci.yml`), two workflows run on a schedule on the main branch:

- `scheduled.yml` (daily): the two images with Trivy (fixable HIGH and CRITICAL), NuGet packages (every severity, indirect ones included) and npm packages (high and critical). A finding fails the run.
- `zap-baseline.yml` (weekly): an OWASP ZAP baseline (passive scan) of the web and the API image, started in the runner with the dev stack and invented data. ZAP has the two containers of the run as its only targets. Accepted findings are in `deploy/zap/baseline.conf`, each with its reason and limited to one rule and one page; a new finding fails the run.

Both logs print counts only, because the repository and its logs are public and a list of open findings would be a list of open weaknesses of every installation of the same version. A failed run is the signal: GitHub mails the people who maintain the workflow. For details run the same command locally (`trivy image`, `dotnet list package --vulnerable --include-transitive`, `npm audit` in `frontend/`, and for ZAP the baseline against the locally built web image with the same pinned ZAP image and `-c deploy/zap/baseline.conf`), and keep what you find private until it is fixed (SECURITY.md).

## 9. Admin hygiene

- [ ] Every account with a privileged role (see `configure-mfa.sh`) has TOTP; the number of administrators is small.
- [ ] People who leave the board lose their roles on the day of the resolution; check the role list every six months.
- [ ] A person who can change the database or the secrets is not the only person who can restore the system:
      at least two named persons can restore (emergency plan).
