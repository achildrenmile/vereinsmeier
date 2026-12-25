# ADR 0012: Offices and reports to the authority

Status: accepted (2026-12-12). Requirements: UC-G-01, UC-G-02. Points under "To be confirmed" are assumptions.

## One source for the current function
- `OfficeTerm` is one term of one member in one function. A re-election is a new term; the old one stays.
- `Member.PraesidiumFunction` stays as a **derived column**. Lists and pages read it as before. `OfficeDirectory.SyncAsync` writes it in the same transaction as every change of a term. For starts and ends recorded in advance, `OfficeSyncWorker` does it at startup and right after midnight, club time. It is a worker of its own, so no failing daily job can stop it, and it tries again after an error. Nothing else may write the column, except the anonymisation.
- Whoever needs the people in office on a day (quorum, votes, invitations, recipients of mails) calls `OfficeDirectory.PraesidiumAsync` with that day. It calculates from the terms and does not wait for the worker. For a meeting it is the day of the meeting, for a general assembly the day before.
- A person with several functions has them separated by a comma, in the order of the settings. Compare with `OfficeFunctions.Has`, never with `==`. Function names therefore contain no comma.
- The migration invents no dates. A function entered before there were terms stays in force and is listed as "ohne Funktionsperiode" until somebody records the term with its real date or clears the entry.
- Minutes and the meeting page show the function on the day of the meeting. A general assembly shows the state before its own elections, a Präsidium meeting the state including changes of that day. People without recorded terms keep the current entry, because nothing else is known.

## Who may do what
- The Präsidium records, ends, undoes and deletes terms freely, also one person alone and without a resolution. The app does not block this and does not mail everybody about it. Instead everything is logged and visible.
- Every step writes an audit entry with old and new values. The term keeps the kind of the last change, when and by whom. `GET /api/offices/changes` shows the entries on the page, also for deleted terms. Notes stay redacted; names come from the member record, so they disappear with the anonymisation.
- An appointment, start or end dated before the day on which it was entered is marked "rückwirkend eingetragen". This is separate from "nachgetragen", which means: without a resolution of the register.
- Taking back the end of a term that was recorded as club history makes it a running term. The confirmation says so, and the log names it (`HistoryReopened`).

## Terms
- An election needs an adopted resolution of the general assembly, a co-option one of the Präsidium. Its date is the date of appointment; a term may start later, never earlier. An appointment can also be recorded without a resolution, with its real dates and the mark "nachgetragen"; if the register already existed on that date, a person has to confirm it. A removal can name its resolution, but need not. This includes terms that are already over (club history); they suggest no roles and no reports.
- `EndedOn` is the first day without the function. The planned end changes nothing: the holder keeps the function and is shown as "abgelaufen" until a person records a re-election, a successor or the end.
- A successor or re-election names the terms it ends. They end on the first day of the new term, in the same transaction.
- `ResignationNeedsSuccessor` (default: yes) follows the statutes. With it, a resignation only marks the term as "Rücktritt erklärt". Without it, an effective date is recorded and the function ends on that day.
- A function has a number of seats (default 1). A term is refused if it would need one more on any day. Members with an entry from before there were terms count as holders from today on, so nobody gets a seat that is taken. Fewer seats than holders can be saved; the settings then say who is over. Entries are serialised by an advisory lock, which is taken before the lock of the auditor terms.
- The casting vote needs exactly one holder of the chair function. With two, a tie is not decided: recording it is refused, a circular resolution ends without a result, and the page shows the conflict.
- A circular resolution keeps the group and the holder of the casting vote from its start (`ChairMemberIds`). Somebody whose term ends meanwhile can still vote in it, somebody who comes later cannot. For those started before this column existed, the holder is calculated for the day of the start.
- Dates more than 100 years away are refused. Function names contain no control or formatting characters.
- Auditors and office holders exclude each other in both directions, also for terms that start later. The day of a handover may be the same.
- Fewer than two persons is a warning that has to be confirmed, not a refusal: a death or a resignation cannot be refused.
- A resolution for the confirmation of a co-option has to be one of the general assembly, not older than the co-option. If the general assembly refuses, a person records the end.
- The last general assembly is the latest one held in the app, or the date of the latest recorded election. The interval is a setting of at most five years (§ 5 (2) VerG). If none is known and none is planned, the page says so and the Präsidium gets one mail a year about it; no date is guessed.
- Login roles are only suggested, as in ADR 0009. Each function in the settings can name one. A role opens the pages, but it does not make anybody Präsident: the approval of expenses (UC-K-02) takes the function from the term of the day through the confirmed account link (`OfficeHolder`). Who has no link or no term approves nothing, and the page says which of the two is missing.
- A mistaken entry can be deleted until it was reported to the authority. The audit log keeps the deletion.

## Reports to the authority
- A term with a resolution opens a report in the same transaction, due 28 days after the **appointment**, not after the start (§ 14 (2) VerG). For a term recorded later the person says whether the authority still has to be told.
- A change of the club's address for service opens a report, due 28 days after the day of the change. The first entry does so only if the person says that the authority does not know the address. A second change before the report updates the open one and keeps its earlier deadline.
- A resolution marked "ändert die Statuten" opens a report without the four weeks. The warning not to act on the changed statutes stays until a person enters the day from which they may be used. The app does not compute the waiting period, because the authority can extend it. Adopted resolutions with "Statut" in the title and without the mark are listed as a hint.
- A departure without a successor can be reported on request, marked as voluntary and without a deadline. While it is open it is shown as a warning, and one reminder comes 14 days after it was created.
- Missing details are named, and text and PDF then carry "ENTWURF – unvollständig". Recording a report as done with missing details needs the statement that they were given to the authority directly.
- Reminders by mail: 14 days after the event and 7 days before the deadline, once each, one mail if both have passed. The dashboard shows open reports every day, also after the deadline. Mails name the function, not the person; this also applies to the reminders about terms. The reminder jobs hold the advisory lock, so two workers send one mail. Undoing an end and reopening a report arm the reminders again.
- The app never sends a report and never says that one was made; it stores what a person entered: date, channel, optional note. A confirmation is a text, not a file.

## Personal data
- Place of birth, a different birth date and a different address belong to the open report only. They are deleted in the transaction that closes it, as done or as not needed. Reopening does not bring them back. If the report stays open, a daily job deletes them `ReportDetailMonths` (default 6) after they were first entered; corrections do not prolong this. The page shows the date.
- These fields, the name, the notes and the club's address for service carry `[AuditRedacted]`.
- Members see current functions with names (`GET /api/offices/current`), nothing else.
- The module has its template `offices` in the record of processing and its periods in `RetentionPeriods`. Terms and reports are part of the export, without the logins of other people and without the free notes, which may be about third parties; the export says that there is a note. A running term or an open report blocks the anonymisation; the retention overview lists every reason, not only the first. The anonymisation removes name, notes and queued mails; function, dates and resolution stay.
- If the club's address contains the street of a person who asks for erasure, the request names this as work for a person.

## To be confirmed
- Re-elections are reported again.
- Names of former holders disappear from the terms with the anonymisation of the member.
- The authority may want a report when somebody leaves without a successor; the app calls it voluntary.
- Weekends and holidays do not move the deadline.

## Consequences
- After the update the Präsidium checks functions, years and the ZVR number in the settings and records the current terms. Until then quorum and mails work with the old entries.
- The configured chair function must exist in the list of functions.
- The audit log keeps earlier functions of a member, also after the anonymisation (open point of ADR 0005).

## API
Präsidium: `GET|POST /api/offices`, `POST /api/offices/check`, `GET /api/offices/warnings|agenda-suggestions|changes`, `POST /api/offices/{id}/confirm|resign|end|undo-end|role-granted|role-withdrawn`, `DELETE /api/offices/{id}`, `POST /api/offices/unrecorded/{memberId}/clear`; `GET|POST /api/authority-reports`, `PUT /api/authority-reports/service-address`, `PUT /api/authority-reports/{id}/details`, `GET /api/authority-reports/{id}/text|report.pdf`, `POST /api/authority-reports/{id}/done|not-needed|reopen|statutes-usable`. Linked members: `GET /api/offices/current`.
