# ADR 0011: Data protection

Status: accepted 2026-12-12 as working assumptions; the points under "To be confirmed by the Präsidium" are still open.

## Context
UC-P-01 to UC-P-05 ask for a record of processing activities, a list of processors, a register of data subject requests, a breach register and versioned privacy information. The club is the controller and decides. The app provides templates, deadlines and evidence. It gives no legal advice and never claims compliance.

Legal basis of the deadlines: Art. 12(3) GDPR (one month, extension by up to two), Art. 33 (72 hours), § 132 BAO (seven years for accounting records).

## Decision
**Module.** Everything lives in `src/Vereinsmeier.Api/Privacy/`, with one settings row of its own (`PrivacySettings`). Access needs the Präsident or Vizepräsident role. The breach register is also open to the Kassier, because every Präsidium member has to be able to record a breach.

**Record (UC-P-01).** Templates describe what this app does. Erasure periods come from the settings at every read; only the text a person last checked is stored. If both differ, the entry shows "prüfen" and blocks the approval. An approval stores the whole content as an immutable version with a hash, the date of that day and the approver. The client sends the hash it has shown, so nobody approves a change they have not seen. Approved versions keep the contact person's name after an anonymisation, as evidence.

New processing in the app needs a template in `ProcessingTemplates.All` and its periods in `RetentionPeriods.For`. The takeover of existing data (UC-T) has its own template, also after it is finished, because the period runs on.

**Processors (UC-P-02).** `ExternalServiceGate` decides whether an optional service may be used. It fails closed: unknown service, no entry, missing content, ended contract or no release all mean no. Every change to an entry withdraws the release, and a release needs the state of the entry that was shown. A feature calls `RequireAsync` right before each use. The app calls no external service yet.

**Requests (UC-P-03).** Deadlines are calendar months in the local time of the club; a missing day becomes the last day of the month. Weekends and holidays are shown but do not move the deadline. An extension counts if the person was told within the first month. It may be recorded later; the day of the notice and the day of the entry are both kept and audited. Export and erasure need a checked identity. People who are not members are found by email address and name, because families share addresses; records with another name are only listed as a hint. The export names the existence of internal notes, not their content. An erasure shows first what goes, what stays and why; it uses the existing retention service and the existing deletion of applications. Member record, applications and the terms of an external auditor go in one transaction with the files last, so a failed erasure changes nothing and can be repeated. The staging area of the takeover (ADR 0010) mixes lists of many people. A staged person counts as the one asking if it is linked to the member, or if address and name match; a record without a real name only if nobody else uses the address. Everything doubtful is named to the Präsidium and never exported. An erasure empties the records like a finished takeover and keeps the hashed row keys until the end of its period, so that the next import does not bring the person back. Anonymising a member also empties the linked staged records. Data the function finds but does not erase is listed, and the person deciding adds the reason. Open claims, unreturned items, an active membership or another open request block it.

**Breaches (UC-P-04).** The deadline is 72 real hours after the time entered, also when the clocks change. Entries cannot be deleted. "No report" needs a reason and is refused when the risk is high; raising the risk removes an earlier decision. Corrections are in the audit log with old and new value, so the form asks not to enter names. The app prepares a text to copy and reports nothing itself.

**Privacy information and consents (UC-P-05).** Published versions are immutable and public at `/datenschutzinformation`; earlier ones stay public. The footer links there as soon as a version is published, before that to the configured URL. The application form and the personal link of the takeover send back the version they showed, and the privacy declaration stores it. A new version never changes earlier declarations. The declaration texts are recorded per version label, and a label cannot be reused for other texts. The latest photo declaration of a member decides what the member list shows.

**Yearly review (UC-P-06).** One row per review (`privacy_reviews`), checklist and assessments as JSON text, so each change is one audit entry. Completion sets the real day in club time and the user, stores the facts shown that day, and fixes the row: the save guard (`IFinishable`) refuses any later change or deletion, as for the other fixed records; there is no database trigger. A review is current until the day twelve months after completion. The reminder job sends to the contact person (else the Präsident and Vizepräsidenten, else the Präsidium) once, then after `ReviewReminderMonths` (default 1); reminders before the last completion do not count. Starting, completing and the job take one advisory lock, so there is one open review and no duplicate mail. The mail names no person.

## To be confirmed by the Präsidium
1. Answered requests are deleted after **36 months**. This is a setting (Datenschutz → Kontakt). The law names no period; 36 months follow the general limitation period for damages (§ 1489 ABGB).
2. The Kassier sees and edits the breach register, but not the other data protection pages.
3. Breach register, approved records and published privacy information are kept without an end date.
4. An erasure on request anonymises a former member at once instead of after the normal period. Bookings stay until the end of the BAO period; resolutions, minutes and earlier values in the audit log stay. In the minutes this means the text: the name in the attendance list becomes "Anonymisiert" (ADR 0006).
5. The contact person gets the mails but no access without a Präsidium role.
6. All texts: templates of the record, draft of the privacy information, suggested answer to an erasure request and text for the authority.
7. The yearly review treats "never done" as due and sends the first reminder at once; the interval between reminders is a setting.
8. **OPEN, needs a legal opinion:** the legal basis for keeping resolutions, minutes and earlier values in the audit log after an erasure. The app names Art. 6(1)(f), Art. 5(2) and Art. 17(3)(e) GDPR as a working assumption.

## Consequences and limits
- The audit log keeps earlier member values after an anonymisation (open point of ADR 0005). The erasure answer says so.
- Receipts, unmatched bank lines, other mails and Keycloak accounts are not deleted automatically. The record says so.
- A restriction (Art. 18) is recorded, not enforced.
- Photo consent can be withdrawn in the app by members only. Applicants have to write to the club.
- The yearly review (UC-P-06) reads approval dates, processors, requests, retention and role suggestions from this module and the offices module, and shows them as facts only.
