# ADR 0010: Taking over existing member data

Status: accepted (2026-12-12). Requirements: UC-T-01 to UC-T-04.

## Context

The member data of a club is scattered over a spreadsheet, website accounts, mail contacts, a chat group and bank statements (UC-T-01 to UC-T-04). Much is missing or contradictory, and only people can decide who is a member.

## Decision

### Staging is separate from members

- The module `Takeover` has its own five tables. `Member` has no "staged" status, so fee runs, mails, invitations, statistics and exports cannot pick up a staged person by mistake.
- A source has rows. Every row starts as a person of its own. Merging only sets a reference (`MergedIntoId`); values, contradictions and gaps are computed from the rows each time. This makes a merge reversible until the takeover.
- A value chosen by a person is stored with the values known at that moment. A later import never overwrites it: an unknown value shows up as a new contradiction.
- All writes are serialised by an advisory lock. Lock order: takeover, member numbers, audit log.

### Import

- CSV (delimiter and encoding detected, Windows-1252 included) and XLSX. Limits: 5 MB, 25 MB unpacked (counted while unpacking, not read from the archive header), 2000 rows, 100 columns, 500 characters per cell, 5000 rows in the whole staging area.
- The app never stores the uploaded file. Preview and import both send it, and the API keeps it in memory. Only mapped columns are stored. Columns whose name or content looks like a password, hash or token are not offered and are refused if requested.
- Formulas are not evaluated: the result stored in the file counts. Results of formulas that refer to other files are left empty.
- A row is recognised by the chosen key column, otherwise by login or name. Several rows with the same key are told apart by their contact data. What stays unclear becomes a new row, so the data of two people is not mixed.
- Rows missing from a newer file stay and are marked. Whether somebody left or the list is incomplete is for a person to decide.
- Bank sources use the credits already imported for fees. Name, last payment and amount are stored; the IBAN is only part of a hashed key.

### XLSX library

`DocumentFormat.OpenXml` 3.5.1 (MIT). Its transitive dependencies are `DocumentFormat.OpenXml.Framework` 3.5.1 (MIT) and `System.IO.Packaging` 10.0.2 (MIT). More convenient libraries pull in SixLabors packages with a split licence, so they are not used.

### Duplicates

Same email, phone or call sign is a strong match, a similar name a weak one. A shared address or number with different names is marked as a possible family. The app only suggests. Open strong matches block the takeover, weak ones do not. Rejections are stored per row and survive a repeated import.

### Personal link

- Tokens work as in ADR 0008: random, only the hash is stored, sent in the URL fragment, with expiry and rate limits. Unknown, expired, replaced and revoked links give the same answer.
- The link shows only the person's own valid values. A contradictory value is left out, because it may belong to somebody else. After submitting, the link shows nothing.
- The link stops working when the Präsidium changes the address, merges the person or sends a newer link.
- The form sends back the version of the privacy information it showed. It is refused if a newer one was published since, and the number is stored with the member's privacy declaration (ADR 0011).
- The answers are one more source. The takeover is blocked until the Präsidium has reviewed them. For minors they become a source only after the guardian has confirmed through a mail of their own.

### Takeover

- Preview and execution use the same code. The execution carries a hash of the preview and is refused if anything changed since.
- New members get the next number, the type "supporting" unless chosen otherwise, and their real entry date. An unknown entry date stays empty and is shown as "unbekannt"; `Member.AppliedOn` is now optional for the same reason.
- Any other member type follows the rules of UC-M-11: it needs an adopted resolution of the body that decides about a change from supporting member to that type (`MemberTypes.DecidedBy`). If two bodies are responsible, the people are taken over in two steps. Types that pay no fee stay free, and such a person cannot be the payer of a household with members who pay.
- A resolution is optional for supporting members. A referenced one must be adopted and not older than the first source. It keeps its own date; the takeover is recorded with the current time. It cannot be used again to change the type of the same member.
- The entry date of a member taken over, or an unknown one, can be entered or corrected later in the member record, or set back to unknown. It cannot be after the takeover or in the future. A date from an admission in the app stays fixed.
- A person linked to an existing member updates it. Number, type, fee category, household and a known entry date of that member do not change.
- No claims, mails, onboarding items or login invitations are created. The preview says what the next fee run will do, calculated with the rules of the fee run.

### Deletion

- Finished persons lose all values at once. Only hashed row keys stay until the end of the period, so that importing the same file again does not bring them back. People decided as "not a member" are finished with the next takeover.
- An erasure on request (UC-P-03) empties the chosen person in the same way. Anonymising a member empties the records linked to it and removes the link.
- When nobody is left, or 90 days (`Club:Takeover:RetentionDays`) after the last import, all tables and the related mails are emptied. Answers through the personal link do not prolong the period.
- The audit log records every change, but the values are redacted.

## Working assumptions

The use cases leave these points open. They can be changed without a new data model:

- Member types other than supporting need a resolution at the takeover.
- "Today's date" of the resolution means: the resolution has its real date, the takeover gets the current time.
- Staging data is emptied completely when nobody is left; until then, finished people leave only hashed keys.
- Open strong duplicates block the takeover, weak ones only give a hint.
- Former members and people with an open application are blocked; they go through an application.
- Rows missing from a newer file stay and are marked.

## Consequences

- The hashed keys are pseudonymous, not anonymous, until they are deleted.
- A person wrongly finished as "not a member" comes back only through a new source.
- Reading scanned forms (UC-T-05) can add rows to a source of the kind "application forms". The paper archive (UC-T-06) can refer to the created member; nothing here depends on it.
