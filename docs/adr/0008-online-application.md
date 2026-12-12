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
- The public form answers a duplicate address exactly like a success. The address itself gets a notice, at most one in 24 hours. Validation errors never mention existing applications or members.
- The mail to an unconfirmed address contains nothing that was typed into the form. Names that could carry a web address are rejected, because the applicant's name is mailed to the guardian.
- The confirmation period counts from the submission for both confirmations. Expired applications are ignored everywhere before the daily job deletes them.
- A proof or guardian that the category or age does not need is not stored. The content type of a proof comes from its first bytes; it is served as attachment only.
- All writes of the intake run under one Postgres advisory lock, so parallel requests cannot pass the duplicate check or confirm twice.
- A used challenge is remembered in memory until it expires: this needs a single API replica.

## API contract
Enums are JSON strings, dates `yyyy-MM-dd`, errors `422 {error}`. Property names are camelCase.

### Public (anonymous)
- `GET /api/applications/form` → `{ feeCategories: [{key,label,amount,maxAge,requiresProof}], declarations: [{kind,text,required,url}], textVersion, course: {name,fee,startsOn}|null, confirmationDays }`
- `GET /api/applications/challenge` → `{ challenge, difficulty }`
- `POST /api/applications` (rate limited) → `201 {}`. Body: `{ firstName, lastName, email, phone, callSign, birthDate, street, postalCode, city, feeCategory, proof: {fileName, contentBase64}|null, household: [{firstName,lastName,birthDate,email,phone,callSign}], course: bool, guardianName, guardianEmail, statutesAccepted, privacyAccepted, photoConsent, textVersion, challenge, nonce, website }`
- `POST /api/applications/confirmation` `{token}` → `{ role: "Applicant"|"Guardian", applicantName, confirmed, declarations: [{kind,text}] }` (reads only)
- `POST /api/applications/confirm` `{token}` → `{ status, waitingForGuardian }`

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
