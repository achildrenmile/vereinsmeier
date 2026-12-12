# ADR 0009: Member types and auditor terms

Status: accepted (2026-12-12). Requirements: UC-M-11, UC-K-05.

## Member types
- Three types: `Supporting`, `Ordinary`, `Honorary`. Labels live in one place per side: `Members/MemberTypes.cs` and `frontend/src/memberTypes.ts`.
- Per type the settings hold the deciding body, the vote in the general assembly and the fee duty (`Club:MemberTypes`, editable under "Einstellungen"). Defaults: the Präsidium decides about all types; only ordinary members vote; honorary members pay nothing. At least one type must have a vote. An empty settings column means that the configuration applies.
- A type is granted and revoked by its own body. If the general assembly is responsible for the old or the new type, only its adopted resolution is accepted. A resolution of the other body does not count, in either direction.
- Admission knows only `Supporting` and, if the Präsidium decides about it, `Ordinary`. An honorary membership is granted to a member by a resolution of its own. The public form and the paper form have no field for a type; a value sent anyway is ignored.
- Warnings do not block. The change from ordinary to honorary, the change of an ordinary member with a Präsidium function to any other type, and the change of a paying household head to a type without a fee, need `confirmWarnings`. The app does not touch the Präsidium function.
- `MemberTypeChange.RecordedAt` was added so that minutes show the type a person had when the meeting started, even if the same assembly changed it. Older entries only have a date; one from the day of the meeting counts as made before it.
- The vote check and the minutes use the same basis: the type at the start of the meeting and the voting types of the meeting (`Meeting.VotingTypes`). These are copied from the settings with the first resolution of a general assembly, or at closing, and no longer change. Meetings closed before this was stored have no copy and follow the current settings; the app does not guess what applied then.
- A supporting member can become honorary as well; the use case does not forbid it.

### Fees
- The fee run skips types without a fee duty. Existing claims are never cancelled by a type change; the member page lists the open ones.
- Only the head of a household is charged (UC-M-08). If the head is free of fees, nobody would be charged for the others. The app does not choose another payer; it warns at the type change, at the member and in the fee run, and the Präsidium sets another person of the household as payer (`POST /api/members/{id}/household-payer`). Existing claims stay with the old payer.

## Auditor terms
- `AuditorTerm` is one term of one person: a member (`MemberId`) or an external person (name, email). A re-election adds a term. Terms of one person must not overlap. Entries are serialised by an advisory lock.
- `Appointment` says which of the two cases of § 5 (5) VerG it was: `Elected` needs an adopted resolution of the general assembly, `Provisional` one of the Präsidium. `AppointedOn` is the date of that resolution. A provisional term ends with the first general assembly held after it, whatever was planned. A general assembly counts as held if its meeting is closed or has attendance, or if the register has a resolution of it.
- An appointment from before the app can be recorded without a resolution, with its real date and the mark `RecordedLater`. This is only possible for dates before the first entry of the resolution register.
- The first fiscal year can be the one before the start at the earliest, the last one the year of the planned end at the latest. The length from the settings (default 5 years) is a warning, not a limit, because the statutes decide.
- Ending a term early needs the real day, not a future one. The fiscal year of that day and later ones are then no longer covered; a replacement audits them.
- An entry made by mistake can be deleted as long as no audit report exists for a covered year. The audit log keeps the deletion.
- Two auditors as a minimum and the deadlines of § 21 VerG are law and therefore constants. Closing the fiscal year in the app counts as the statement: 5 months after year-end, then 4 months after the closing date, or after the 5 months as long as the year is open. A year without bookings in the app is never called overdue. Every other past year stays in the warnings until its statement and its audit exist.

### Independence: what the app knows and what a person checks
Refused:
- an active member with a Präsidium function, and an external person with the email address of one;
- an address listed in `Club:KassierEmails`;
- a login account with the role `praesident`, `vizepraesident` or `kassier`, **if** the app can ask Keycloak. The `kassier` role exists only there. The app reads the effective roles through the admin API of ADR 0008, for members through the confirmed account link, for external persons by address. Without that configuration, without a linked account, or when Keycloak does not answer, the roles are unknown. The check says so and the entry is possible.

Warned, with confirmation: traces in a fiscal year to be audited, namely a function in the audit log, presence in Präsidium meetings or circular resolutions, and cash entries created or approved by the linked account. Changes made directly in the database are not in the audit log, so the absence of a warning proves nothing.

A person always has to confirm that the independence was checked. The form names what the app cannot see: the roles when they are unknown, handling of club money outside the app, and close family or business ties.

The independence is checked again later: a member who takes on a function loses the access and no longer counts as a valid auditor. An account that has both `rechnungspruefer` and a finance role keeps the finance view but cannot write findings or the report.

### Access
- The role `rechnungspruefer` alone opens nothing. The policies `FinanceRead` and `Audit` contain `AuditorTermRequirement`. Präsident, Vizepräsident and Kassier are not affected.
- The account is matched to a term by the `AccountLink` the Präsidium confirmed (members, never by address) or by the login address (external persons). The address counts only if the token says `email_verified: true`; a missing claim counts as not verified.
- Reading: fiscal years up to the last one covered by a term that has started, and all earlier ones. After the end of a term this stays until a person withdraws the role, because the last audit often happens after it. Later years are refused. Writing findings and the report: only years within a term. For other years the overview names the reason (`writeRefusal`) and the page shows it instead of the forms.
- The year comes from `{year}` in the path. Other endpoints name their source with `.FiscalYear(...)`: query parameter, finding, receipt (earliest booking that uses it), or "any term" for data that belongs to no year. An endpoint that names nothing refuses auditors. A test walks through all registered endpoints of both policies.
- `/api/cash/accounts` hides accounts opened after the last covered year. `/api/audit/verify` returns only whether the audit log is intact, and to the Präsidium whether the database account of the app can only add entries.
- Refusals are `403 { error, code: "auditor_term" }` with a German text, which the web app shows.

### Roles, reminder, report
- The app never changes a role in Keycloak. It lists whom to give the role and from whom to withdraw it; a person ticks this off, with user and time.
- The daily job reminds the Präsidium once per term, 120 days before its end by default, unless the person already has a following term. The mark is set in the same transaction as the mails.
- After a configurable number of consecutive elected terms (default 2, 0 = off) the app suggests considering a change. Provisional terms do not count, a gap of more than a year ends the sequence.
- An audit before the closing of the fiscal year is possible. The page warns before saving. The report and its PDF carry a note until the report is saved again after the closing, because bookings may have changed in between. The note also explains an overdue statement next to a finished audit.
- A new audit report takes the names from the terms that cover the year; without such a term it cannot be written. The names are stored as text. Later changes, and reports from before this change, stay as they are unless somebody explicitly takes over the current names.

### Personal data
- Name, email and the note at the end of a term carry `[AuditRedacted]`, and so do the names in the audit report from now on. Values already in the log stay there, because the log cannot be changed.
- External auditors are anonymised `PersonalDataRetentionMonths` after the last day of their last term, including the queued mails. Dates, fiscal years and the resolution stay. A member with a running term is not anonymised before it ends.
- Members find their terms in their own export. For external persons the Präsidium downloads it (`GET /api/auditors/{id}/export`).
- Names inside stored audit reports stay, because they are part of the report to the general assembly.

## Consequences
- **After the update, existing auditor accounts see nothing until their term is recorded**, and members among them need a confirmed account link. Record the current terms right after the deployment; elections from before the register can be recorded later with their real date.
- External auditors need a login account with the address of the term, the role and a verified address. It is created in Keycloak by hand.
- `AuditReportInput` has no field for names any more.

## API
Präsidium: `GET /api/member-types`, `GET /api/members/export.csv?status=&type=&q=` (the filters of the member list), `POST /api/members/{id}/type {type, resolutionId, confirmWarnings}`, `POST /api/members/{id}/household-payer`, `GET|POST /api/auditors`, `POST /api/auditors/check`, `POST /api/auditors/{id}/end|role-granted|role-withdrawn`, `PUT /api/auditors/{id}/contact`, `DELETE /api/auditors/{id}`, `GET /api/auditors/{id}/export`. Finance: `GET /api/fees/runs/notices`. Finance and auditors: `GET /api/audit/years/{year}/overview`.
