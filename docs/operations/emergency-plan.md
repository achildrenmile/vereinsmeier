# Emergency plan (template, one page)

Copy this page, fill in the blanks, print it and keep one copy offline with the person in charge and one with the
deputy. Check the contents twice a year.

| | |
|---|---|
| Valid from | ____ |
| Person in charge (name, phone) | ____ |
| Deputy (name, phone) | ____ |
| IT operator (name, phone, contract / hours) | ____ |
| Data protection contact of the club | ____ |
| Hosting provider support (contact, customer number) | ____ |
| Where the backup key and the recovery credentials are kept | ____ |

## When to use this plan

Lost or stolen device of an administrator, suspected unauthorised access, unusual changes in the audit log, a failed
audit verification, data sent to the wrong recipients, ransomware, a published vulnerability that affects the system,
or the system is down.

## First hour

1. **Write down** time, who noticed it, what was seen. Do not delete anything; keep logs and screenshots.
2. **Contain**, in this order, as far as needed:
   - Reset the password and the second factor of the affected account; sign the sessions out in Keycloak.
   - Disable the affected account or role assignment.
   - Rotate the secrets that may be exposed (table in [hardening.md](hardening.md)). The database has two accounts: `vm_app` of
     the application and the owner account for migrations; if the owner's password may be exposed, rotate both.
   - If the system itself is compromised: take the web app offline (maintenance page), keep the database and the
     disks as they are for the investigation. Do not rebuild before a copy exists.
3. **Tell** the person in charge and the operator. The person in charge decides about the next steps; the tool only
   reports, it does not decide.
4. **Check** `GET /api/audit/verify`, the Keycloak admin events and the login events for the time in question.

## Personal data breach (GDPR)

1. The club decides within a day, with its data protection contact, whether personal data may have been affected.
2. If there is a risk for the persons: **notify the data protection authority within 72 hours** after becoming aware
   of it (Austria: Datenschutzbehörde, online form). If the risk is high, inform the persons concerned without
   delay and in plain language.
3. Record the breach in the application's breach register (what, when, which data, how many persons, measures), also
   if no notification is made, together with the reason.

## Recovery

1. Find the cause and close it before restoring (otherwise it happens again).
2. Restore into a clean environment from the last backup made before the incident
   (database, files and Keycloak together; [backup-restore.md](backup-restore.md), and the test dates in the operator's restore notes). Hold the mail outbox before the worker gets its SMTP settings. With two database accounts:
   create both, restore as the owner, run the migrate command, then start the application (hardening.md, section 2).
3. Rotate all secrets, create new administrator accounts with a second factor, remove the old ones.
4. Run `deploy/keycloak/check-realm.sh` and `GET /api/audit/verify`; log in with each role once.
5. Data entered after the backup is re-entered from mails, bank statements and paper; do not backdate anything. Repeat erasures (Art. 17 GDPR) made after the backup.
6. Switch the web app back on; tell the members what they need to do (e.g. choose a new password).

## After

Within two weeks: short report (timeline, cause, effect, measures), update this plan and the hardening checklist,
decide by resolution about lasting changes.

## System down, no sign of an attack

Check the status of the proxy, then the web container, API and database in this order; look at the last change and
roll back to the previous image digest if it began right after a deployment. If the log says `permission denied` for a
table, run the migrate command again; it sets the rights of the application's account. If the database is damaged, restore
as above. Tell the members by mail or the club's usual channel if the outage lasts more than a day.
