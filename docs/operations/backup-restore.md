# Backup and restore

What to back up, in which order, how to prove that a backup can be restored, and what to do after a restore. The steps
were run end to end with invented data in all tables (members, applications, fees and payments, cash book, receipts with
files, meetings with closed minutes, resolutions, office terms, inventory with photos, privacy records, auditor reports,
mail outbox), once with one database account and once with two (owner and `vm_app`).

## What belongs to a backup

| Part | Where it lives | How |
|---|---|---|
| Application database | PostgreSQL | `pg_dump --format=custom --no-owner --no-privileges`, with the owner account or a read-only account (`pg_read_all_data`). `vm_app` cannot dump. |
| File storage | `Storage__Root` (volume) | Receipts (`inbox/`, `archive/`), application proofs, inventory photos, processor agreements, and `keys/` (the data protection keys). One archive, taken after the database dump. The folder `archive-work/` (temporary pictures of the paper archive, removed after an hour) is left out of the archive and of the manifest. |
| Keycloak | its own PostgreSQL database | `pg_dump --format=custom` with Keycloak's own account. Restore into the same Keycloak version. |
| Configuration and secrets | secret store, deployment files | Connection strings, `Identity__ClientSecret`, SMTP and IMAP settings, club settings in the deployment. Not in the dump, not in the script. |
| Database accounts | PostgreSQL | Not part of a dump. Keep the commands that create the owner and `vm_app` (see [hardening.md](hardening.md#2-database-one-account-to-migrate-one-to-run)). |
| Audit tip | outside the backup | The id and hash of the newest audit entry (`manifest.tsv`, line `audit_tip`). Keep it somewhere else too (see below). |

`deploy/backup/backup.sh` does the first three in the right order and writes a manifest with row counts, table checksums,
file hashes and the audit tip. It is a reference: copy it, or do the same with your platform's tools.

```bash
PGURL='postgresql://owner@db/vereinsmeier' STORAGE_DIR=/data/storage \
KC_PGURL='postgresql://keycloak@kcdb/keycloak' \
  deploy/backup/backup.sh /backups/$(date +%F)     # password through ~/.pgpass or PGPASSFILE
```

## Order, and whether to stop the application

**Database first, then files, then Keycloak.** The application writes a file before the row that points to it, so a row in
the dump always has its file in an archive taken later. The other order loses files: in a test with uploads running during the
backup, "files first" gave 17 of 96 rows without a file, "database first" gave none (only 3 extra files that no row points
to, which is harmless).

The application does not have to be stopped. `pg_dump` sees one consistent snapshot, and the manifest is taken from the same
snapshot. Two small windows remain, and `check-restore.sh` reports both:

- A receipt that is confirmed between the dump and the archive is moved from `inbox/` to `archive/`; the row in the dump
  still names the old file. Repeat the backup.
- Keycloak is a separate database, so its state is from a slightly different moment. A person who was invited in
  between exists in only one of them. Take the Keycloak dump right after the application's.

For a copy that is exact to the second (for example before an upgrade), stop the API and the worker first.

## Encryption and off-site copy

- The archive contains personal data and, unencrypted, the data protection keys (the application logs "No XML encryptor
  configured"). Encrypt the backup before it leaves the host (for example `age`, `gpg`, or the encryption of your backup
  tool), and keep the key apart from the backup.
- Keep at least one copy in another place and under another account than the production system, so that an attacker or
  an operator mistake in production cannot delete it. Keep several generations (for example 7 daily, 4 weekly, 12 monthly).
- Back up at least daily. Everything entered since the last backup is lost in a disaster.
- Write the audit tip of each backup into a log that is stored separately. The hash chain proves that nothing inside the
  log was changed, but it cannot show that the newest entries were cut off. Only the tip can.

## Test the backup

Run after every backup (cron or the backup job), at least weekly:

```bash
deploy/backup/check-restore.sh --dump db.dump --storage storage.tar.gz --manifest manifest.tsv
```

It starts a PostgreSQL container of its own (no published port), restores into it, and prints `PASS`/`FAIL` lines without
personal data (counts, table names, row ids only). Exit code 0 if everything passed, 1 if a check failed, 2 if it could not run.
It never connects to another database, refuses a target that is not empty, and removes the container and its files on exit,
also after Ctrl-C. Checks:

1. dump has the custom format, restores without errors; storage archive is readable and has no links;
2. audit chain intact (the same rule as `GET /api/audit/verify`, computed in SQL);
3. every file reference of receipts, application proofs, photos and agreements has its file; receipts also have the same hash;
4. data protection keys are in the archive;
5. with `--manifest`: row count and checksum of every table, the newest audit entry and every file hash equal what the
   backup recorded.

Smoke test of the application on the restored copy (optional, needs the API image that runs in operation):

```bash
deploy/backup/check-restore.sh --dump db.dump --storage storage.tar.gz --manifest manifest.tsv --smoke-api registry.example.org/vereinsmeier-api:<tag>
```

The image is started next to the throw-away database (it shares its network, so nothing else is reachable), read-only and
without root, with `VM_ROLE=api`, no SMTP host and no receipt mailbox, so that no mail can leave. It applies migrations that are
newer than the dump, must answer `/healthz`, the audit chain must still be intact afterwards (the same SQL rule as above), and
the number of sent and processed mails must be unchanged. `GET /api/audit/verify` itself needs a login and is part of step 8
of the real restore; the smoke test proves the same chain without one. Without the switch nothing of this runs.

Without a manifest only the dump and archive themselves are checked; a dump that is complete but old, or an archive that
lost a photo no row points to, cannot be noticed. Use the manifest.

Proof that the checks fail when they should (run against a good backup): truncated dump, a file removed from the archive,
a file with changed content, one audit entry changed, key files removed, and a non-empty target each end with `FAIL` and exit 1.

A full drill (all steps below, with Keycloak and workers, and a login with every role) once a year, after every major
upgrade of PostgreSQL, Keycloak or the application, and after changing the deployment. Write down the date and how long it took.

## Restore, step by step

With the small sample data set the restore itself took seconds (dump 2 s, migrate command 16 s) and Keycloak was ready after about 90 s (Keycloak's start
dominates). Plan more for large data and files.

1. **Empty environment.** PostgreSQL of the same major version; a separate database and account for Keycloak.
2. **Accounts.** Create the owner and, if used, `vm_app` (`CREATE ROLE vm_app LOGIN NOSUPERUSER ...`, `\password`), and an empty database
   that belongs to the owner. Accounts and rights are not in the dump.
3. **Keycloak.** `pg_restore --exit-on-error --no-owner --no-privileges` into its empty database, start the same Keycloak
   version without `--import-realm`. Check `deploy/keycloak/check-realm.sh`.
4. **Files.** `tar -C <Storage__Root> -xzf storage.tar.gz`; owner of the files is the API's user (uid 1654 in the image).
5. **Database.** As the owner:
   `pg_restore --exit-on-error --no-owner --no-privileges --dbname=vereinsmeier db.dump`.
6. **Migrate.** Run the migrate command with the owner account (`VM_ROLE=migrate`, `Db__AppRole=vm_app`). It sets the rights of
   `vm_app` again (until then `vm_app` gets `permission denied`) and applies migrations that are newer than the dump.
   With one account the application migrates itself or you run the command as before.
7. **Start the worker without mail** (`Mail__SmtpHost` empty; the worker then logs "Mail:SmtpHost not configured; mails stay in
   the outbox"), then the API. Do not start the mail worker before the next section.
8. **Check.** `GET /api/audit/verify` is intact and (two accounts) `appendOnly` is true; log in with each role; open a receipt,
   a photo and the PDF of closed minutes; a save works.
9. **Mails** (next section), **then** give the worker its SMTP settings.
10. **Afterwards** (below).

## Mails queued, sent or created between backup and restore

The mail outbox is in the database, and so is what the daily jobs have already done. A restore returns both to the moment of the
backup, but the mail server has not forgotten anything:

- A mail that was queued at the time of the backup and sent afterwards is queued again and **sent a second time**.
- Reminders, dunning notices, and other mails that the jobs created after the backup are created and sent again, because
  the marks that say "already sent" are older than the mails.
- Mails that were created after the backup and never sent are gone, and nobody will notice.

In the test, a restored worker with mail enabled sent 20 mails that had all been delivered before (16 queued at the backup, 4
created by the jobs at start). Decide per mail, with the log of the mail server as the source:

```sql
-- as the owner; the outbox is not part of the audit log
SELECT id, kind, status, created_at FROM outbox_mails WHERE status = 'Queued' ORDER BY created_at;
UPDATE outbox_mails SET status = 'Failed', last_error = 'Held after restore: may have been sent before the failure'
 WHERE status = 'Queued' AND created_at <= now();
```

Held mails show as failed on the page *Postausgang*; the Präsidium can send a single one with "Erneut senden" if
the mail server shows it was not delivered. After that, enable mail. Mails sent for fee notices and reminders have a record in
`sent_mails` of the backup time only; check the fee run of the current year by hand.

Receipts that arrived by mail after the backup are not in the restored database, but the mails were moved to the processed
folder of the receipt mailbox. Move them back to the inbox; duplicates are recognised by their hash.

## What to do afterwards

- **Erasures made after the backup must be repeated (Art. 17 GDPR).** The restored database has the persons again, and the
  request that recorded the erasure is gone with the data entered after the backup. Go through the erasure requests of
  the time since the backup (mails, paper, your own log) and run them again; tell the persons if it matters to them. Keep
  a short list of erasures outside the database (date, request number, no names) so that this is possible.
  Backups that still contain erased data are deleted when they expire; say so in the privacy information.
- **Passwords and secrets.** After a restore because of an incident, rotate everything: owner and `vm_app` passwords,
  Keycloak admin and client secrets (`Identity__ClientSecret`), SMTP and IMAP credentials; end all sessions in Keycloak and
  ask users to choose new passwords. After a plain hardware failure, passwords from the backup still work (the test
  logged in with a password that was changed after the realm import) and need no change.
- **Data entered after the backup** is entered again from mails, bank statements and paper. Do not backdate: the restored audit
  log ends at the backup, new entries continue the chain (checked: a save after the restore extended the chain and verified).
- Members who were accepted or invited after the backup have to be told; their Keycloak accounts exist only if the Keycloak
  dump was taken after the invitation.
- Inform the data protection contact if personal data of persons may have been lost or exposed (see the emergency plan).

## Where the application falls short

Findings of the restore test; none loses data by itself, but each needs the care described above.

| Finding | Effect | Workaround |
|---|---|---|
| No switch that holds the outbox. | A restored worker sends mails again that were delivered before. | Empty `Mail__SmtpHost`, then the SQL above. |
| Missing data protection keys are replaced silently by new ones, and keys lie unencrypted in the storage. | Tokens in flight (the challenge of the public application form) become invalid; nothing else uses the keys today. The keys are a secret that belongs in an encrypted backup. | Back up `keys/`; `check-restore.sh` fails without it. |
| The audit chain does not show that the newest entries were removed. | A backup with a cut-off tail verifies. | Compare the audit tip with the separately stored one (`--manifest`). |
| Only receipts carry a content hash in the database. | Photos, proofs and agreements are checked for existence, not for content. | The manifest has a hash for every file. |
| Erasures after the backup are not tracked outside the database. | They have to be found again by hand. | List of erasures outside the database. |
| The daily job remembers its last run only in memory. | After a restart it runs again; it is safe because it relies on marks in the database, but see mails above. | None needed. |
