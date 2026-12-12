# ADR 0008: Online application, admission and onboarding

Status: accepted (2026-12-12). Requirements: UC-M-01, M-02, M-02a, M-06, M-08, M-09, M-10.

## Data model
- `MembershipApplication` is separate from `Member`. Member records are created only when the admission becomes effective. Rejected, lapsed and closed applications are kept for the retention period counted from `ClosedAt`, not from the acceptance. Unconfirmed, rejected and lapsed applications are deleted as whole rows, including household, declarations, proof file, related `sent_mails` and `outbox_mails`.
- The audit log is append-only and hash-chained, so a value written there can never be removed. Personal properties of an application carry `[AuditRedacted]`: the log shows who changed which field and when, not the value.
- Status: `Unconfirmed → Applied → Accepted → Completed`, or `Rejected`, or `Lapsed`. A transition is checked in the service and protected by the row version (`xmin`).
- `Declaration` stores the exact text shown, its version and the time. On admission it moves to the member (`MemberId` set, `ApplicationId` cleared). Photo consent can be revoked.
- The first membership fee lives on the application until it is paid. The admission then creates the member(s), a paid `FeeClaim` for `FeeYear` for the applicant (so the fee run does not charge again) and the cash book lines.
- Entry date: the day the payment is confirmed in the app, never backdated. `MembershipFeePaidOn` holds the real payment date.
- Payment references are counted per fee year in `application_reference_counters` and never repeat, even after applications were deleted.
- After `PaymentLapseDays` an unpaid acceptance lapses. Only an unassigned credit with the payment reference holds this back; a credit that matches by name and amount is reported to the deciders once.
- `Member.Status = Applied` and the resolution-based admit/reject stay only for records that existed before this change.

## Bot protection
No third-party service and no new dependency. `GET /api/applications/challenge` returns a server-signed (Data Protection) challenge valid for 30 minutes; the browser finds an integer `nonce` so that `SHA-256(UTF-8(challenge + ":" + nonce))` starts with `difficulty` zero bits (`Application:ChallengeDifficulty`, default 16; 0 in tests). A challenge is accepted once. In addition: rate limit per IP, honeypot, double opt-in.

## Links in mails
Confirmation tokens are 256-bit random values; only the SHA-256 hash is stored. Links point to the web app (`PublicUrl`) with the token in the URL fragment, so it does not reach server logs, and the page needs a click: mail scanners that open links do not confirm anything. Decision links only open the application (`/antraege/{id}?aktion=annehmen|ablehnen`); they never change a status.

Sent mails stay in `outbox_mails`, so a raw token is readable in the mail body there until the link is used. On confirmation the body is replaced by a short note; a link that is never used expires after `ConfirmationDays`, and the daily job deletes the application together with its mails. Backups made in between can contain a token, which is worthless after use or expiry.

## Intake rules
- The public form answers every valid submission the same way, whatever is known about the address. An application in progress (`Applied`, `Accepted`) or a membership stays untouched and the address gets a notice, at most one in 24 hours. Validation errors never mention existing applications or members.
- An `Unconfirmed` application does not block its address: a new submission replaces it completely (row, proof, mails, tokens), also after the applicant confirmed and while the guardian is still missing. This covers mistyped guardian addresses, lost mails and applications by strangers. A paper entry replaces it as well.
- The confirmation page shows what was entered, so that the recipient notices data typed in by somebody else.
- Mail limits per recipient and 24 hours: `Application:ConfirmationMailsPerDay` and `Application:GuardianMailsPerDay` (default 3 each). Above the first the form answers as usual and changes nothing; above the second the applicant's confirmation is refused with 429 and a message, and the link can be used again later. The counts are kept in memory only: the mails of a replaced application are deleted, and keeping the address elsewhere would defeat that. A restart resets them. Addresses of the same mailbox count together: the part after "+" is ignored, and for Gmail the dots.
- At most `Application:MaxUnconfirmed` (default 200) unconfirmed applications can be open; above that the form answers 503 for every address alike.
- One client can submit `RateLimit:ApplicationsPerHour` (default 5) forms per hour and, by IPv6 /48 or IPv4 address, `RateLimit:ApplicationsPerDay` (default 20) per day, so that a single sender cannot use up that number. Many senders together still can: the form then pauses until applications are confirmed or expire. Open applications are not replaced early, because their link was promised until a date.
- Rate limits count an IPv6 client by its /64. The client address comes from `CF-Connecting-IP` only if the request arrives from `RateLimit:TrustedProxies`. All clients share 65,536 counters, which bounds the memory.
- An unknown link is answered before the lock is taken.
- The mail to an unconfirmed address contains nothing that was typed into the form. Names that could carry a web address are rejected, because the applicant's name is mailed to the guardian.
- The confirmation period (`ConfirmationDays`) counts from the submission. The guardian has at least 3 days from the moment the own mail is sent, which is the time of the applicant's confirmation. Expired applications are ignored everywhere before the daily job deletes them.
- A proof or guardian that the category or age does not need is not stored. The content type of a proof comes from its first bytes; it is served as attachment only.
- All writes of the intake run under one Postgres advisory lock, so parallel requests cannot pass the duplicate check or confirm twice.
- Used challenges and mail counts are remembered in memory: this needs a single API replica.

## API contract
Enums are JSON strings, dates `yyyy-MM-dd`, errors `422 {error}`. Property names are camelCase.

### Public (anonymous)
- `GET /api/applications/form` → `{ feeCategories: [{key,label,amount,maxAge,requiresProof}], declarations: [{kind,text,required,url}], textVersion, course: {name,fee,startsOn}|null, confirmationDays }`
- `GET /api/applications/challenge` → `{ challenge, difficulty }`
- `POST /api/applications` (rate limited) → `201 {}`, `503 {error}` when too many are unconfirmed. Body: `{ firstName, lastName, email, phone, callSign, birthDate, street, postalCode, city, feeCategory, proof: {fileName, contentBase64}|null, household: [{firstName,lastName,birthDate,email,phone,callSign}], course: bool, guardianName, guardianEmail, statutesAccepted, privacyAccepted, photoConsent, textVersion, challenge, nonce, website }`
- `POST /api/applications/confirmation` `{token}` → `{ role: "Applicant"|"Guardian", applicantName, confirmed, declarations: [{kind,text}], details: [{label,value}] }` (reads only). `details` is what was entered, with German labels; empty once this person has confirmed
- `POST /api/applications/confirm` `{token}` → `{ status, waitingForGuardian }`, `429 {error}` when the guardian's address got too many mails

### Präsidium (`Policies.Praesidium`)
- `GET /api/membership-applications?status=` → `ApplicationListItem[]`: `{ id, status, name, callSign, feeCategory, courseName, submittedAt, decidedAt, total, suggestedPayments }` (number of suggested bank lines)
- `GET /api/membership-applications/{id}` → all fields of the application without token hashes, plus `age`, `household`, `declarations: [{kind,text,textVersion,givenAt}]`, `hasProof`, `requiresProof`
- `GET /api/membership-applications/{id}/application.pdf`, `GET /api/membership-applications/{id}/proof`
- `POST /api/membership-applications` (paper form: same body as the public form without challenge; status `Applied` at once)
- `POST /api/membership-applications/{id}/acceptance-preview` `{ memberType, exemptionProofUntil, courseFee }` → `{ feeYear, membershipFee, courseFee, total, dueOn, reference, subject, body, free }`
- `POST /api/membership-applications/{id}/accept` `{ memberType, exemptionProofUntil, courseFee, courseFeeReason, subject, body }`
- `GET /api/membership-applications/{id}/rejection-preview` → `{ subject, body }`
- `POST /api/membership-applications/{id}/reject` `{ internalNote, subject, body }`
- `POST /api/membership-applications/{id}/close` `{ internalNote }`: closes an `Accepted` application without any recorded payment by hand (status `Lapsed`, mail to the applicant, Präsidium informed)
- `GET /api/membership-applications/{id}/payment-suggestions` → `[{ transactionId, bookingDate, amount, counterpartyName, remittanceInfo, byReference, difference }]`
- `POST /api/membership-applications/{id}/confirm-payment` `{ transactionId|null, kind: "Bank"|"Cash", paidOn, membershipFee, courseFee, accountId|null, note }`: the person decides how the amount is split. `membershipFee > 0` makes the accepted application effective; `courseFee` can be confirmed later on a `Completed` application.
- `GET /api/onboarding` → `[{ memberId, memberName, callSign, courseName, items: [{ id, kind, blocked, createdAt, doneAt, doneBy }], login: "None"|"Invited"|"Linked"|"Unavailable" }]`
- `POST /api/onboarding/items/{id}/done`, `POST /api/onboarding/items/{id}/reopen`
- `POST /api/onboarding/members/{memberId}/invite` (creates the login account or sends the invitation again)
- `/api/settings` additionally reads and writes `application` (`ApplicationOptions`) and `course` (`CourseOptions` or null).

### Linked member
- `GET /api/me/declarations` → `[{id,kind,text,textVersion,givenAt,revokedAt}]`; `POST /api/me/declarations/{id}/revoke` (photo consent only)

## Login accounts
The app creates the account in Keycloak through the admin API with a confidential service client (`Identity:BaseUrl`, `Identity:Realm`, `Identity:ClientId`, `Identity:ClientSecret`), assigns the role `mitglied`, stores a confirmed `AccountLink` and lets Keycloak send the mail for password setup. An address that already has an account is never linked automatically; that stays with the confirmed link request (ADR 0005). Without configuration the invitation is reported as unavailable and everything else works.
