# ADR 0007: Mail outbox and club settings in the app

Status: accepted (2026-12-11)

## Mail outbox
- `IMailSender` keeps its signature. The default implementation (`OutboxMailSender`) does not talk to SMTP: it adds the mail (recipient, subject, body, attachments, In-Reply-To, a fixed Message-ID) to `outbox_mails` in the caller's `VereinsDb`. The row is stored by the caller's next `SaveChangesAsync`, in the same transaction as the business change: no mail for work that was rolled back, no lost mail for work that was saved.
- Callers that queue a mail without saving afterwards (e.g. the receipt mailbox reply) are covered: when the scope ends, still unsaved mails are saved, unless other unsaved changes show that the caller's work did not complete; then the mail is dropped with a warning.
- A `SentMail` recorded in the same save (same recipient and subject) is linked to the outbox row (`sent_mails.outbox_mail_id`); the row takes its kind and related id. The worker writes the outcome back to that entry, or creates one for unlinked mails, so every mail is recorded.
- The worker role (`MailOutboxWorker`) delivers due mails every `Mail:OutboxPollSeconds`. Each row is locked with `FOR UPDATE SKIP LOCKED`, so several workers never send the same mail. A failed attempt is retried after `Mail:OutboxRetryBaseSeconds`, doubling per attempt (max. six hours); after `Mail:OutboxMaxAttempts` the mail is `Failed`. Präsidium sees queued and failed mails in "Einstellungen → Postausgang" and can send them again. Delivery is at-least-once; the fixed Message-ID lets receivers detect a duplicate. Circular mails are delivered at most once (ADR 0013).
- Delivered rows are kept (body and attachments) as the record of what was sent.

## SMTP robustness
- EHLO/HELO name: `Mail:HeloDomain`; empty means the domain of `Mail:FromAddress`, never the pod name (suspected cause of SMTP hanging after DATA in the cluster).
- `Mail:TimeoutSeconds` (default 60) per connect/command; a whole delivery is cancelled after four times that.
- Failures are logged with stage (connect, authenticate, send), host, port, EHLO name and the server's status, never with user names or passwords.

## Club settings
- Name, IBAN/BIC, approval threshold, fee categories and amounts, dunning levels (days, label, own text) and mail texts are edited in "Einstellungen" and stored in one `club_settings` row. When the row exists it replaces the `Club` configuration section; deleting it (`DELETE /api/settings`) returns to the configuration.
- Consumers keep using `IOptions`/`IOptionsSnapshot`/`IOptionsMonitor<ClubOptions>`: an `IPostConfigureOptions` applies the row (read through a 30-second cache, `Club:SettingsCacheSeconds`, invalidated on save), and `IOptions<ClubOptions>` is replaced by a variant that rebuilds when the row changes. Other processes (worker) see a change after the cache time.
- The row is `IAudited`: each save writes old and new values to the audit log. IBAN check digits (mod 97) and BIC format are validated; fee categories still used by members cannot be removed; unknown placeholders in mail texts are rejected.
- Mail texts use placeholders such as `{vorname}`, `{jahr}`, `{betrag}`, `{faellig}`, `{iban}`, `{verwendungszweck}`, `{stufe}`, `{gegenstand}`; the defaults are the previous built-in texts.
- Branding (logo, colours) stays in the web app's `config.json`; the settings page shows it read-only.

## Roles
- Settings and outbox are Präsidium only (`praesident`, `vizepraesident`, with MFA like all privileged policies).
- `admin` is a purely technical account: it has no access to member, financial, settings or outbox data (these contain personal data). Technical settings (SMTP, IMAP, database, Keycloak) are environment variables and secrets managed by operations, so there is nothing for `admin` to edit in the app.

## Logs (2026-12-12)
- Log lines never contain recipient addresses; the server's answer is shown in full only in "Postausgang". Errors of the database are logged with their code, without host, user or values.
