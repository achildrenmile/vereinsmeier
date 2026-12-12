# ADR 0013: Circular mail to members

Status: proposed (2026-12-12), implements UC-N-01. ADR 0012 is left to the offices (UC-G-01).

## Context
The Präsidium writes to all or some members from the app. Nobody may see other addresses, nobody may get a mail twice, and nothing may go out without a person who has seen the number. The outbox (ADR 0007) delivers at least once, which is right for an invitation but not here.

## Decision
**Drafts on the server.** A circular mail is a draft until it is sent; every change checks the state that was shown. Preview, test mail and sending read the stored draft, so what is previewed is what is sent. The preview returns a number and a hash over text, attachments, reply address and recipients. Sending needs both, recomputes them and refuses if anything differs. Club information also needs the confirmation "Diese Mail enthält keine Werbung"; the API refuses without it, and it is stored with the mail and in the audit entry.

**Test mails** go only to the confirmed address of the signed-in account, at most `Mail:CircularTestMailsPerHour` per hour. They are counted in a table of their own with account id and time, so that deleting a draft does not reset the limit. The daily job deletes the entries after a day; export and anonymisation cover them.

**Recipients.** One pure function (`CircularMailAudience.Resolve`) decides for the preview, the sending and once more before each delivery:
- Active members only, also for persons added by hand.
- One mail per address. Somebody without an address is reached through the paying member of the household. Members without a usable address are listed.
- Club information leaves out who switched it off, and who could only be reached through a paying member who switched it off.
- Advertising needs the consent of the person and of every active member who owns the address, because all of them read it. The latest declaration counts.
- Functions come from `Member.PraesidiumFunction`, read in `CircularMailAudience.CurrentFunctions` only. With the terms of office (UC-G-01) only that method changes. Courses come from the applications of members.

**Sending.** One transaction under an advisory lock sets the mail to sent and queues one outbox row per address; address and circular mail are unique in the database. A second click finds the mail sent and changes nothing. Attachments are stored once with the circular mail and added at delivery.

**Delivery at most once.** For circular mails the worker commits "handed over" before it talks to the mail server and the result afterwards. If the connection breaks during the transfer, or the process dies, the result is unknown: the mail is marked *unclear* and never repeated automatically. A person can send this single mail again after a question that names the risk. Clear refusals are retried as usual and can be sent again together. Other mails keep at-least-once delivery.

**Stopping.** Any Präsidium member can stop a mail that is being sent, after a question. One transaction under the circular lock takes the outbox rows that were not handed over, also those waiting for another attempt, marks their recipients "vom Präsidium gestoppt" and deletes the rows. Outbox rows are locked before recipients, as in the worker, so each mail is either handed over or stopped. Mails in delivery, unclear and failed ones stay as they are; one in delivery that fails afterwards is stopped instead of repeated. A second click changes nothing. After a stop nothing of this mail can be sent again, neither singly nor together, nor from the mail log; who still wants to write creates a new mail.

**Sending limit.** `Mail:CircularMailsPerHour` counts every attempt of the last hour. Other mails go first and are not held back. Because hours can pass, the recipient is checked again before delivery: who left, switched off or withdrew gets nothing, and a corrected address is used.

**Mail text.** Plain text with `{vorname}` and `{verein}`; every other text in braces is refused. Names are not allowed in the subject, because it stays in the mail log. The HTML part is escaped by `MailHtml`; control characters are removed from subject, names and file names. The footer names the club, the reply address, the settings page and the link to switch off. Advertising starts with "Werbung von …" (§ 6 ECG). No tracking.

**Link to switch off.** The token holds kind and member ids, encrypted with ASP.NET Data Protection. Nothing is stored for it, it does not expire and it still works after the recipient list is deleted. It can only switch off, shows no names and needs a click, because mail scanners open links. It applies to every person the mail was addressed to. The two public endpoints accept at most 8 KB and have a rate limit of their own (`RateLimit:MailPreferencesPerHour`), so that many clicks after a mail do not lock out applicants.

**Consent to advertising** is a declaration of its own kind with text, version and number of the privacy information, given only by the signed-in member from the age of 14 (§ 4 (4) DSG). A version label never stands for two texts. A withdrawal, by the member, by the link or recorded as a request (UC-P-03), informs the contact person.

**Attachments** are PDF, JPEG or PNG by content, at most ten, together at most `Mail:CircularAttachmentsMaxMb`.

**Data protection.** The audit log names who did what and when and the hash of the content, but no text, address or member. Recipient list, single mails and their log entries are deleted after the period in the settings (12 months); text, attachments, sender, time and numbers stay. Drafts go after the same period. Anonymising a member removes the list entries; a mail that also reached others loses its text. The export lists the circular mails of the member. The record of processing has a template.

## To be confirmed by the Präsidium
1. Only Präsident and Vizepräsident (roles `praesident`, `vizepraesident`) have access, as elsewhere in the app.
2. The text of the consent to advertising and the footer.
3. A shared address gets advertising only if every owner agreed.
4. A paying member who switched off club information also gets none for household members without an address.
5. Applicants cannot consent to advertising in the application form; they can after admission.

## Consequences and limits
- The keys of ASP.NET Data Protection (`Storage:Root/keys`) must be kept and backed up, otherwise links in old mails stop working.
- "Sent" means that the mail server accepted the mail. Later bounces arrive in the mailbox of the sender and are not read by the app.
- A course can only be chosen if it was booked with the online application.
- A name written into the text by hand stays in the archive, also after the person is anonymised.
- There is no `List-Unsubscribe` header: one-click needs an endpoint without a question, which the link avoids on purpose.
