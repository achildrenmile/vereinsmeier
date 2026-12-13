# ADR 0014: Tasks from resolutions and meetings

Status: accepted (2026-12-12). Requirement: UC-B-05.

## Task
- A task belongs to a resolution, to an agenda item or to nothing. Agenda items have no id, so the task keeps the meeting and the text of the item. The code for tasks never writes to a resolution or a meeting.
- A due date cannot be in the past when it is set. The day of creation, assignment and closing is set by the server. A closed task is not opened again; a new task is created instead.
- "Done" and "dropped" are final. The texts of a closed task can still be corrected, for example to remove a name; person, date and status stay.
- The Präsidium creates, changes, reassigns and closes all tasks. The responsible person sees the own tasks and can mark them as done (`/api/me/tasks`). Dropping stays with the Präsidium, because it decided that something has to be done.
- Changes lock the row and carry the revision the person has seen. Of two people only the first one wins; the other one is asked to reload.

## Question after a resolution
- `TaskQuestion` is created in the same save as an adopted resolution, in the one place all resolutions go through (direct, meeting, circular). Rejected resolutions and those from before this feature have none.
- It is answered by "Keine Aufgabe" or by the first task of the resolution. The first answer stays. Resolutions that only admit members are not asked about: those linked to nothing but applicants, and those used for an admission with nothing else linked. This is judged when the questions are read, because the admission follows the resolution. Until it is answered the question is shown with the resolutions, in the meeting and on the task page; it blocks nothing.

## Responsible person
- The app knows a login only through a confirmed account link (ADR 0005). So "has an app login" means: active member with a confirmed link. The form names members of the Präsidium without one.
- "Neu zuweisen" is worked out when the list is read, not stored: the person left the club, has no link any more, or had a function in the Präsidium when the task was given to them and has none now. A member without a function can be responsible; then only the first two reasons apply. Choosing the same person again is allowed and confirms them without the function.
- A person in that state no longer sees the task and gets no reminders. The Präsidium sees it on the dashboard.

## Reminders
- Dates: 3 days before the due date, on it, then every 7 days, in club time. The daily worker job sends the latest date not yet served. After a pause of the worker only one mail goes out, not one per missed date. Dates up to the day of the assignment are covered by the mail about the assignment.
- Each task has its own transaction: lock the row, judge again, queue the mail and store the served date in one save. Two workers or a restart therefore send nothing twice, and one failing task does not stop the others.
- Subjects hold no text of the task, because the mail log keeps them.

## Agenda
- An agenda cannot be changed after the meeting was created, so "preparing" is the form for a new Präsidium meeting. It lists the open tasks, overdue ones first, and a person takes them over one by one. The suggestion names no person, because the agenda goes out by mail.

## Data protection
- Texts are free text and can name people. The audit log records that they changed, not what they said.
- Done and dropped tasks without a resolution are deleted after `Club:Tasks:RetentionMonths` (default 24, 1 to 120, editable in the app) together with their mails. Tasks of a resolution stay with it. Open tasks are never deleted on their own.
- The export of a member holds the tasks they are responsible for or closed, with title, note (if responsible) and result. Other people in these texts are replaced by "[andere Person]": the names of everybody the app knows, also a first or last name alone, call signs, and every address, phone number and IBAN that is not the member's own. This masks too much rather than too little. The app cannot recognise a person it does not know; whoever answers a request is told to read the texts first. The export a member downloads alone goes out unread, so it holds only title, dates and status, and says that the Präsidium gives out further texts on request.
- The anonymisation of a member removes the link to the tasks, the login that closed them, the full name in the texts and the mails. An open task stays and needs another person; it does not block the erasure.
- The app cannot tell who is meant by a name in a text. For access and erasure requests it lists the tasks that contain the full name of the person, and a human decides.
- The record of processing has a template "Aufgaben aus Beschlüssen und Sitzungen". A record that was approved before needs it added by the Präsidium.

## Handover
- The open tasks of a person appear on their handover checklist (UC-G-03, ADR 0015). Tasks are never ticked there.
