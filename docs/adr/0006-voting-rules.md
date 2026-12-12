# ADR 0006: Voting rules

Status: accepted (2026-12-11), extended 2026-12-12 (expulsion, statutes, dissolution)

Implements UC-B-02. The rules live in `Governance/Resolution.cs` (`Voting`) and are unit-tested in `VotingRuleTests`.

## Conflict of interest
- Per resolution, Präsidium members with a conflict are recorded (`ConflictedMemberIds`). They do not vote and do not count for quorum or majority; they are still invited and may be present.
- Quorum without them: the configured ratio `Club:PraesidiumQuorum` / Präsidium size applied to the members without conflict, rounded up, at least 1. Example with quorum 3 of 4: one member conflicted → all 3 others must be present; two conflicted → both others.
- If every Präsidium member is conflicted, the Präsidium cannot decide (the matter goes to the general assembly).

## Majority and casting vote
- Simple majority of yes over no; abstentions do not count.
- Tie: the vote of the chair (`Club:ChairFunction`, default "Präsident") decides.
- If the chair is conflicted there is **no casting vote**, and no deputy steps in: a tie means the motion is rejected. The same applies when the chair abstained or did not vote.

## Expulsion of a member
- The exit reason "expulsion" needs a **unanimous** Präsidium resolution: everybody present who may vote is recorded with yes. A no, an abstention or a missing vote is not unanimous. There is no casting vote in this case, because a tie already has a no. Termination because of arrears keeps the ordinary Präsidium resolution.
- The member concerned does not vote and does not count, and neither do members with a conflict of interest. If more votes are recorded than others were present, the app refuses and says so.
- Who was absent is not needed: the quorum was checked when the meeting decided. A circular resolution or a resolution entered without a meeting has no attendance, so the whole Präsidium counts: the group fixed at the start, or whoever held a term on the day of the resolution (ADR 0012).
- Checked when the exit is recorded; the message shows the counts.
- Configurable: `Club:Majorities:UnanimousExpulsion` (default `true`).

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
  - `RequireAllToTakePart` (default `true`): every member without conflict must vote (abstaining counts). If `false`, the meeting quorum applies to the number of votes.
  - `RequireUnanimity` (default `false`): every vote cast must be yes; otherwise simple majority with casting vote as above.
  - `DefaultDeadlineDays` (default 7): proposal in the UI.
- Without enough participation no resolution comes about (status "failed", no register entry). A valid result becomes a numbered resolution dated on the real day of the evaluation – never the start date or the deadline.

## Meetings and their minutes (added 2026-12-12)
- Attendance, resolutions and closing are possible from the start time of the meeting on. Before, planning, invitation, motions and the draft of the minutes are possible. The server decides; the page disables the buttons and names the time. Circular resolutions and resolutions recorded without a meeting are not affected.
- Closing stores the name and the Präsidium function of everybody the minutes name, as of that moment: the people present and the members with a conflict of interest (`MeetingPerson`, one row per person). The page and the PDF of closed minutes read these rows, so a later marriage or change of function does not alter them. The member type and the right to vote were already fixed (ADR 0009).
- An open meeting reads the member record. **Meetings closed before this was introduced have no rows and keep reading the member record.** The app does not know the names of that day, so the migration does not fill in anything.
- The resolution register, its PDFs and the links between a resolution and members are not part of the minutes and show the current member record.
- An anonymisation replaces the name and removes the function in these rows as well. The minutes then show "Anonymisiert", as they do without the rows (ADR 0005). Both values are `[AuditRedacted]`, so no copy stays in the audit log. Closing takes the same lock as every anonymisation; otherwise a meeting closed during an erasure could bring the name back.
