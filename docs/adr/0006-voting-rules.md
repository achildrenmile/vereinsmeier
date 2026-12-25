# ADR 0006: Voting rules

Status: accepted (2026-12-11), extended 2026-12-12 (expulsion, statutes, dissolution) and 2026-12-13 (quorum as a share, ending a membership only in a meeting) and 2026-12-25 (who has the casting vote, date of a resolution)

Implements UC-B-02. The rules live in `Governance/Resolution.cs` (`Voting`) and are unit-tested in `VotingRuleTests`.

## Conflict of interest
- Per resolution, Präsidium members with a conflict are recorded (`ConflictedMemberIds`). They do not vote and do not count for the majority. They are still invited and may be present; whoever is present counts for the quorum, because the statutes ask for presence, not for a vote.
- If the share is missed only because members with a conflict are absent, the meeting may still decide once everybody without a conflict is present. The statutes do not settle this case, so the resolution keeps a hint (`QuorumNote`), shown with the resolution, in its PDFs and in the minutes. Example with four members and two thirds (three needed): two conflicted and present → quorum; two conflicted and absent, both others present → accepted with the hint; one conflicted and absent, one other absent → no quorum.
- If every Präsidium member is conflicted, the Präsidium cannot decide (the matter goes to the general assembly).

## Quorum of the Präsidium (changed 2026-12-13)
- All members of the Präsidium were invited **and** at least a share of them is present: `Club:Quorum:Parts` / `Club:Quorum:OfParts`, default 2 / 3, rounded up. The members are those with a current term on the day of the meeting (ADR 0012).
- Before, `Club:PraesidiumQuorum` was a fixed number (default 3). That is two thirds only with four members. The share replaces it. A value that is still configured is no longer used; the settings page shows it together with the share that applies, and the app logs it at the start.
- "All invited" is a recorded fact: whoever the invitation was mailed to (`Meeting.InvitedMemberIds`) or who was invited in another way, as a person records (`InvitedOtherwiseIds`). A member without an address, whose mail failed finally, or who joined after the invitation counts as not invited until then. Meetings invited before this was introduced have no list; for them the sent invitation counts as before.

## Majority and casting vote
- Simple majority of yes over no; abstentions do not count.
- Tie: the vote of the chair (`Club:ChairFunction`, default "Präsident") decides.
- If the chair is conflicted there is **no casting vote**, and no deputy steps in: a tie means the motion is rejected. The same applies when the chair abstained or did not vote.
- Changed 2026-12-25: a casting vote is accepted only if exactly one person holds the function on that day, has no conflict and, in a meeting, is marked as present and may vote. Otherwise the app refuses it with the reason instead of ignoring it; the page then shows the reason in place of the field. Two holders are a data error that a person has to clear up, so the app does not pick one.
- A resolution without a meeting has no attendance list. There the entered vote of the chair stands for having taken part; the other conditions are the same.
- Without a meeting the votes cannot exceed the members of the Präsidium without a conflict. While nobody has a function yet, e.g. right after the installation, this is not checked.

## Date, number and time of entry (added 2026-12-25)
- A resolution of a meeting has the day of the meeting (club time) as its date, because that is when it was decided: terms, the deadline of the report to the authority and the count of assemblies start there. A resolution without a meeting has the day of entry, a circular one the day of the evaluation. Nobody can choose the date.
- The number is the next one of that year, so the numbers of one year are not always in the order of the dates. `EnteredAt` keeps the time of entry; register, page and PDFs show the day when it differs.
- Stored resolutions keep date and number: they are quoted elsewhere. They have no time of entry. When assemblies are counted, the day of the linked meeting is used, so a late entry from before is no second assembly.

## Ending a membership: arrears and expulsion
- Both need an adopted Präsidium resolution **taken in a meeting** that names the member. Circular resolutions and resolutions entered without a meeting are refused. The meeting had a quorum when it decided.
- In the meeting the kind is chosen: `ArrearsEnding` or `Expulsion`. Such a resolution names exactly one member, and these links cannot be changed later. An ordinary resolution that fulfils all conditions is accepted too, e.g. one from before the kinds existed; a resolution of one kind is never accepted for the other.
- The member concerned does not vote and does not count, also as a member of the Präsidium. The app records the conflict of interest by itself.
- **Arrears**: simple majority, with the casting vote as above.
- **Expulsion**: unanimous. Everybody present who may vote says yes; the absent are not needed. A no, an abstention or a missing vote is not unanimous. The statutes do not mention abstentions; the app takes the strict reading and says so. There is no casting vote. Configurable: `Club:Majorities:UnanimousExpulsion` (default `true`).
- Checked when the resolution is recorded and again when the exit is entered.
- It takes effect when it is entered (added 2026-12-25). A future date is refused, otherwise the member would lose vote and login before the date on record. The date is not before the resolution.

## Statutes and dissolution (general assembly)
- Changing the statutes and dissolving the association need two thirds of the valid votes: `3 * yes >= 2 * (yes + no)`. Abstentions do not count, at least one yes is needed, and there is no casting vote.
- The kind of resolution is chosen when it is recorded; the default is the ordinary one with a simple majority. Kind and majority are stored with the resolution and shown in register, minutes and PDF.
- Configurable: `Club:Majorities:QualifiedYesParts` and `QualifiedOfParts` (default 2 and 3). Existing resolutions are not evaluated again.

## § 15.3 business
- Business between the club and a Präsidium member needs a yes from every Präsidium member without a conflict (`RequiresAllPraesidium`). In a meeting the tool refuses to record it otherwise; in a circular resolution the result is "rejected".

## Circular resolution in writing (Umlaufbeschluss)
- Any Präsidium member (account with a confirmed link to the member record, ADR 0002) starts it with motion text and deadline; all Präsidium members are notified by email.
- Each member without conflict votes once (yes/no/abstain) in the app; the vote stores member, login and real timestamp. Votes cannot be changed.
- Evaluation as soon as everybody eligible has voted, otherwise after the deadline (by the worker within a minute or two, or when a vote is attempted). Reading the list changes nothing.
- Rule, configurable in `Club:CircularResolution`:
  - `RequireAllToTakePart` (default `true`): every member without conflict must vote (abstaining counts). If `false`, the share of the meeting quorum applies to the number of votes.
  - `RequireUnanimity` (default `false`): every vote cast must be yes; otherwise simple majority with casting vote as above.
  - `DefaultDeadlineDays` (default 7): proposal in the UI.
- Without enough participation no resolution comes about (status "failed", no register entry). A valid result becomes a numbered resolution dated on the real day of the evaluation – never the start date or the deadline.

## Meetings and their minutes (added 2026-12-12)
- Attendance, resolutions and closing are possible from the start time of the meeting on. Before, planning, invitation, motions and the draft of the minutes are possible. The server decides; the page disables the buttons and names the time. Circular resolutions and resolutions recorded without a meeting are not affected.
- Closing stores the name and the Präsidium function of everybody the minutes name, as of that moment: the people present and the members with a conflict of interest (`MeetingPerson`, one row per person). The page and the PDF of closed minutes read these rows, so a later marriage or change of function does not alter them. The member type and the right to vote were already fixed (ADR 0009).
- An open meeting reads the member record. **Meetings closed before this was introduced have no rows and keep reading the member record.** The app does not know the names of that day, so the migration does not fill in anything. When the Präsidium corrects the name of a member (UC-M-06), the name shown until then is stored for these meetings first.
- The resolution register, its PDFs and the links between a resolution and members are not part of the minutes and show the current member record.
- An anonymisation replaces the name and removes the function in these rows as well. The minutes then show "Anonymisiert", as they do without the rows (ADR 0005). Both values are `[AuditRedacted]`, so no copy stays in the audit log. Closing takes the same lock as every anonymisation; otherwise a meeting closed during an erasure could bring the name back.
