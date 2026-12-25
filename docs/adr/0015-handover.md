# ADR 0015: Handover of functions and access

Status: accepted (2026-12-12). Requirement: UC-G-03. Points under "To be confirmed" are assumptions.

## What is stored
- `EntrustedEntry`: kind (bank authority, account or service, domain, key, device, documents, social media, chat group, other), name, holders (members), one deputy, "where the access is kept" and a flag "important". There is **no field for passwords, PINs or recovery codes**, and the form says so. As a safety net next to the missing field, texts that look like "Passwort: …", "PIN = …" or "Wiederherstellungscode: …" are refused. This catches slips, not intent.
- Holders and the deputy are members, not free text, so a departing person can be found by id. Somebody who is not a member is named in "where the access is kept".
- `HandoverChecklist` (one person, a reason, optional term, the real end, start, close) and `HandoverItem` (kind, source, title, hint, successor, day done, note). Items keep a title as text, so a closed record stays readable when the entry behind it changes.
- Items come from the person's entries, open loans, open tasks, login roles and a standard list. Loans and tasks stay in their own modules: the item only points to them, and its state is read from there (a returned loan counts as done on the day of the return). Such an item cannot be ticked here.
- Items that came from outside the app carry a hint: what the person has to do at the bank, at the provider or in the login system. The app withdraws and changes nothing outside itself.

## Start and suggestion
- The app suggests a checklist when a term ended within the last `SuggestMonths` (default 6), when a resignation is declared and the term has no end yet, and when a member left (or has an exit date) and still has a login, entries or loans. A re-election (the same person holds the same function on the day the old term ended) suggests nothing. Terms recorded as club history never do.
- A person of the Präsidium starts it, from the suggestion or by hand for anybody. There is one open checklist per person (partial unique index). The reason is derived on the server: member left, function ended, resignation, or manual.
- Functions of one person that end together share one checklist: all that have ended or were resigned from when it starts, and those that end on the same day as the first one. The checklist names all of them, so none is suggested again after closing. A function that ends on another, later day gets its own.
- The start never blocks and never changes the term or the member. A checklist can be refreshed while open: new entries, loans and tasks are added once, nothing already on the list changes.

## Working on it
- Ticking sets the real day (club time) and the login; the day is never entered by hand, because nothing is backdated. A ticked item is final. A mistake is explained in a note.
- A successor is named per item (active member, not the person). Ticking an entry item hands the entry over in the list: the departing person leaves the holders, the successor takes the place (holder or deputy).
- An item that cannot be handed over gets a note. A note may name people, so the audit log records that it changed, not what it says.
- Closing needs: every item done (or done elsewhere) or with a note, and a closing person who is **another member of the Präsidium than the departing one**. The closing person is found through the confirmed account link, never by address. A login without a link cannot close, because the app could not tell whether it is the departing person. This is the only block; everything else is logged and shown.
- Items whose state comes from loans, roles or tasks are written down on closing, so the record does not change when a loan comes back later.
- Everything runs under one advisory lock, so ticking and closing, or two people closing, cannot overlap. The second one is told that the list is already closed.

## Reminder
- Weekly (`ReminderDays`, default 7) to the Präsidium while items without done and without note are open and the **real end has passed**. The real end is the one entered at the start, else the end of the term, else the day of the start for a manual or member-left list. A resignation without a recorded end reminds nobody until the end is recorded.
- Each checklist has its own transaction that holds the lock, judges again, queues the mails and stores the day in the same save. Two workers or a restart send nothing twice. After a pause one mail goes out, not one per missed week.
- The mail names no person and no item; it carries the number of open items and a link. The departing person is not a recipient.

## Access and the person's view
- All of `/api/handover` is Präsidium. The departing person sees their own checklists and the PDF record at `/api/me/handover` for as long as the login is linked; they cannot change anything there. They can be the closing person of nobody's list but their own is not theirs to close.
- Overview: single holder (fewer than two distinct holders) is marked on every entry; for important entries it is also a warning on the page. An entry whose holder left the club or whose holders are empty is marked as well.

## Retention and personal data
- Closed checklists are deleted `RetentionMonths` after closing (default 36, 1 to 120, editable in the app), with their items and queued mails. Open checklists are never deleted.
- Anonymising a member removes them from holders, deputies and successors; their checklists lose the link and all notes and stay without a name until their own period ends. An open checklist blocks the anonymisation, like an open term.
- The member export holds entries and checklists of the member with titles, hints and days. Notes and names of other people are not in it, only whether a note or a successor exists.
- The record of processing has a template "Übergabe von Funktionen und Zugängen"; a record that was approved before needs it added by the Präsidium.

## Tasks (UC-B-05)
- `IHandoverTaskSource` is the one place where tasks enter the checklist; `TaskHandover` in the task module implements it and only reads. `OpenAsync` returns the open tasks of a person, `EndedOnAsync` tells for a task and the departing person on which day it ended for them: the day it was closed, or the day of its latest assignment if somebody else has it now.
- A task counts as handed over once it is done, dropped or given to somebody else. The reminder, the warning on the dashboard and the closing all use the same reading.
- The title of a task can name other people. The member export masks them as in the export of the tasks, and an anonymised person's full name is removed from the lists of others as well.
- The removal of a person's data takes the locks of the takeover and of the handover before its first save, and checks again whether something stands in the way.

## Settings
- `Club:Handover` (stored as JSON in the club settings, edited on the handover page): retention months, reminder interval, suggestion window and the standard list (text, optional function). The standard list is a starting point, not a rule of the statutes.

## To be confirmed
- A login without a link to a member cannot close a checklist.
- The day of ticking is the day of the entry, not a chosen date.
- The departing person only reads; the Präsidium ticks.
- Suggestions only for the last six months.
- The yearly check of the list is a point of the yearly review (UC-P-06, ADR 0011).
