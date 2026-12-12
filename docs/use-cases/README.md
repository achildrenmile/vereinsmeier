# Use cases

Priority: MVP / later. Paragraph references (§) refer to typical statutes of an Austrian association; the actual rules are configurable.

### Members
**UC-M-01 Application** – Actor: prospect (public web form, linked from the club website) or Präsidium (paper form). Flow: data entered as on the club's application form (first and last name, address, email, mobile phone, call sign optional, birth date, category, proof for exemption, household members for the family category, voluntary "Amateurfunkkurs" checkbox) → declarations ticked (statutes, privacy information, voluntary photo consent) → status *unconfirmed* → confirmation link by mail (double opt-in) → for a minor, the legal guardian (name, email) confirms through an own link → status *applied* → application as PDF to the applicant and on file → notification to Präsident and Vizepräsidenten (UC-M-02). No signature field and no qualified e-signature: the statutes require an application, no written form; the confirmed email address, the declaration texts with version and the timestamps are the record. Consents are stored with text version and time and can be revoked (Art. 7 GDPR); the core data rests on Art. 6(1)(b) GDPR. Protection against bots and mass submissions: rate limit per IP, honeypot, self-hosted proof-of-work challenge (no third-country service), double opt-in. Retention: unconfirmed applications are deleted after 7 days. Errors: duplicate email; missing mandatory declaration; expired confirmation link; challenge failed. AC: Given an unconfirmed application, Then it is not listed as *applied* and it is deleted after 7 days; Given an applicant under 18, When only the applicant has confirmed, Then the status stays *unconfirmed* until the guardian confirms; Given an application, Then no fee is charged before acceptance. MVP.

**UC-M-02 Admission** – Actor: Präsident or Vizepräsident (roles `praesident`, `vizepraesident`). Basis: the statutes leave admission to the Präsidium (§ 6.2); the Präsidium delegates accepting and rejecting complete applications to these persons by a one-time framework resolution. The club is responsible for that resolution; the app records its reference with every decision but does not enforce it. Flow: mail to Präsident and Vizepräsidenten with "Annehmen" and "Ablehnen" → the link opens the application in the app (login with second factor) → decision there → the whole Präsidium is informed by mail. Accept: status *accepted*; the acceptor gets a prefilled payment mail in club branding (thanks for the application, welcome, membership fee and, if booked, course fee as separate lines, one total, IBAN and payment reference), can edit subject and text and sends it. Free categories become *member* at once. Payment: the bank import suggests the matching incoming payment; Präsident or Vizepräsident confirms it → status *member* (ordinary or supporting) with entry date → welcome mail → invitation to the member login (UC-M-06) → onboarding checklist (UC-M-10). Without payment: reminder to the applicant after 14 days; after 30 days the acceptance lapses and the application is closed. An acceptance from 1 December charges the first fee for the next calendar year. Errors: payment amount differs (shown, decision by a person); decision by a role that may not decide. AC: Given an accepted application without confirmed payment, Then the status does not become *member*, except for free categories; Given a mail link, When it is opened without login, Then no status changes; Given 30 days without payment, Then the acceptance lapses and nothing is charged. MVP.

**UC-M-02a Rejection** – Actor: Präsident or Vizepräsident. Flow: "Ablehnen" → mandatory internal note (visible to the Präsidium only, audited) → prefilled polite mail without reasons (§ 6.3), editable → sent → status *rejected*. Retention: rejected applications are deleted after 6 months. AC: Given a rejection without internal note, Then it cannot be saved; Given a rejected application older than 6 months, Then its personal data is deleted. MVP.

**UC-M-03 Fee category and exemption** – configurable categories, e.g. single EUR 30, family EUR 40 (one household, several persons), free for under 18 (by birth date), pupils from 18 and students with proof and expiry date. AC: Given a student proof that expires, When the next fee run starts, Then the member is charged the normal fee and the Kassier is warned 30 days before. MVP.

**UC-M-04 Change of status** – supporting to ordinary and back only by resolution; history kept. MVP.

**UC-M-05 Exit and termination** – voluntary exit (date), termination for arrears (§ 9.4, after 2 months) or by Präsidium (§ 9.5): the tool *suggests*, a resolution decides, a letter is generated. AC: Given 2 months of arrears, Then the member appears on the termination list, and nothing ends automatically. MVP.

**UC-M-06 Self-service** – member sees and corrects contact data, sees fee status and loans, downloads GDPR export. Members do not register themselves: after admission the app sends an invitation, which creates the login account linked to the member record. Member data (name, address, call sign, birth date, email, phone) is kept only in vereinsmeier; the identity provider holds login and second factor only. AC: Given a person without admission, Then no login account can be created for them. MVP.

**UC-M-08 Household (family membership)** – the family category covers several persons in one household. Each household member is an own member record (own rights, own GDPR access and login) linked to the applicant; the family fee is charged once, to the applicant. Birth date is required for every household member, email and phone are optional. AC: Given a family of three, When the fee run starts, Then one family fee is charged to the applicant and none to the other two. MVP.

**UC-M-09 Course registration and fee** – Settings hold the current course (name, default fee, start) or "no course open"; without an open course the checkbox in the application is hidden. The course fee is prefilled with the default and can be changed per participant with a mandatory reason (audited); it appears as a separate line in the payment mail (UC-M-02), is booked under the cash book category "Kursgebühren" and is also due from members in free categories. Course access is granted only after the course fee is paid; membership becomes effective with the membership fee alone. AC: Given a changed course fee without reason, Then it cannot be saved; Given a paid membership fee and an unpaid course fee, Then the person is *member* and the course items of the checklist stay blocked. MVP.

**UC-M-10 Onboarding checklist** – after admission the member shows a checklist: added to the club Telegram group; with a course also the course Telegram channel and the course access on the club website (WordPress). The acceptor gets the checklist by mail at once; while items are open, a reminder goes after 3 days to the acceptor and to Präsident and Vizepräsidenten. Items are ticked by hand with user and time. TODO (later): create the website account automatically on admission; manual for now. AC: Given an open item after 3 days, Then the reminder is sent once to the acceptor and the Präsident/Vizepräsidenten. MVP.

**UC-M-07 GDPR deletion and retention** – after exit, personal data is deleted or anonymised after the retention period (configurable; financial records 7 years, BAO § 132). MVP.

### Fees and dunning
**UC-F-01 Fee run** – Actor: Kassier. Flow: choose year and due date → preview per category → create claims → mail with PDF notice and EPC-QR code (IBAN, amount, reference `<prefix>-<year>-<member no>`). Errors: member without email (letter PDF instead). AC: Given 40 active members, When the run is confirmed, Then 40 claims exist and Mailpit/SMTP received one mail each with a QR code that decodes to the right IBAN, amount and reference. MVP.

**UC-F-02 Bank import and matching** – Kassier uploads CAMT.053 (or bank CSV) → lines matched by reference, then amount and name → unmatched lines to a manual queue; duplicates ignored by bank transaction ID. MVP.

**UC-F-03 Dunning** – levels configurable (default: reminder 14 days after due, 2nd reminder 30 days after, termination suggestion at 2 months), mail text per level, pause per member. AC: Given a due date of 2026-12-11 and no payment, Then a reminder goes out on 2026-12-25 and the member is on the termination list from 2027-02-12. MVP.

**UC-F-04 Manual payment and cash payment** – recorded with receipt in the cash book. MVP.

### Cash book
**UC-K-01 Bookings** – bank and cash accounts, income and expense with category, date, amount, counterparty, receipt link; fee payments are booked automatically. MVP.

**UC-K-02 Four-eyes approval** – expenses above a configurable amount need approval by a second Präsidium member (§ 15.2). MVP.

**UC-K-03 Year-end** – income/expense statement per year, balance check against bank statement, PDF and CSV export for auditors; closed years are locked. MVP.

**UC-K-04 Audit** – auditors read everything for the year, record findings and the audit report. MVP.

### Receipts
**UC-R-01 Receipt by mail** – Actor: Präsidium member. Flow: photo on the phone → mail to the receipt mailbox (e.g. `belege@<club domain>`) → worker polls IMAP → only whitelisted senders accepted → each attachment (JPG, PNG, HEIC, PDF) stored, SHA256 duplicate check → OCR and optional AI extraction suggest date, amount, supplier, category and a matching bank line → reply mail "received, waiting for confirmation". Errors: unknown sender (ignored, logged); no attachment (reply with hint); duplicate (reply "already filed"). AC: Given a photo from a whitelisted sender, Then within 5 minutes a receipt with suggestion exists; Given the same file again, Then no second receipt. MVP.

**UC-R-02 Web upload** – camera upload in the web app, same processing. MVP.

**UC-R-03 Confirm and file** – Kassier confirms or corrects the suggestion → receipt linked to a booking or bank line → filed as `YYYY/YYYY-MM-DD_supplier_amount.ext`. The tool never books on its own. MVP.

### Resolutions and GA
**UC-B-01 Präsidium meeting** – invitation to all Präsidium members, attendance, quorum check (all invited, configurable quorum, e.g. 3 of 4 present), agenda items, minutes. MVP.

**UC-B-02 Resolution** – motion, votes (yes/no/abstain, members with conflict excluded), simple majority, casting vote of the Präsident; § 15.3 business needs all Präsidium members; circular resolution in writing possible. Date is always the real date, nothing backdated. AC: Given 2 yes and 2 no, Then the Präsident's vote decides. MVP.

**UC-B-03 Resolution register** – numbered list, searchable, PDF export, links to members and bookings. MVP.

**UC-B-04 GA** – invitation to all members incl. supporting members at least 2 weeks before by email with agenda (tool blocks shorter notice), motions until 3 days before, online or on site, attendance list, votes (only ordinary members), minutes. MVP.

### Inventory
**UC-I-01 Item** – name, category, serial number, location, value, purchase date, condition, responsible person, photo, QR label. MVP.

**UC-I-02 Loan** – lend to a member with return date, reminder mail when overdue, history. MVP.

**UC-I-03 Maintenance** – maintenance and check log per item. MVP.

### Branding and presentation
**UC-D-01 Club branding** – Actor: admin (deployment). Colours (primary, secondary, accent, background, text), logo, favicon, font and club name come from the per-club configuration (`config.json`, mounted per deployment), never from code; one image serves every club. The fee notice PDF uses the same logo and primary colour. The logo is supplied once as SVG or as a square raster image of at least 1024 × 1024 px; header, favicon, login page and PDF use scaled versions of that one source, never a separate low-resolution copy. AC: Given a club configuration with colours and logo, When the app loads, Then header, navigation, buttons and the public application form show them; Given no branding configuration, Then a neutral default theme is used. MVP.

**UC-D-02 Imprint and privacy** – every page, including the public application form and the login page, links to the club's imprint (§ 5 ECG, § 25 MedienG) and privacy information (Art. 13 GDPR). Texts or URLs come from the club configuration. The privacy information covers what the app processes (member data, fees and bank data, receipts, mail, login, retention periods), not only the club website. AC: Given a configured imprint and privacy text, Then both are reachable in one click from every page without login. MVP.

**UC-D-03 Branded login** – the OIDC login (Keycloak) uses the same colours, logo and imprint/privacy links. The repo ships a generic, configurable Keycloak login theme; club assets are mounted per deployment. AC: Given the club theme is active in the realm, Then login, TOTP setup, password reset and the mails Keycloak sends show the club logo and colours. MVP.

**UC-D-04 Responsive layout** – all functions work on desktop, tablet and phone (mobile-first). Navigation collapses on small screens, wide tables become cards or scroll inside their card, touch targets at least 44 px, camera upload for receipts on phones. AC: Given a viewport of 360 px, 768 px and 1280 px width, Then every page is usable without horizontal page scrolling and every action is reachable. MVP.

### Member types and auditors
Status: proposed, not yet confirmed.

**UC-M-11 Member types** – three types: *Fördermitglied* (supporting), *ordentliches Mitglied* (ordinary) and *Ehrenmitglied* (honorary). Every application starts as supporting; the applicant cannot choose another type. The member list always shows the type as a visible label, can be filtered and sorted by it, and shows the number per type; exports contain it. Extends UC-M-04: a change of type needs a resolution, carries the real date and keeps the history. Per type, the settings define which body decides (Präsidium or general assembly), whether the type may vote in the general assembly and whether it pays a fee; the statutes are decisive. Honorary members have no vote and the normal fee rules until the club has set this. The type is separate from the fee category (UC-M-03). AC: Given a new application, Then its type is supporting; Given a member without a resolution, Then the type cannot be changed to ordinary or honorary; Given honorary members without a vote in the settings, Then they do not count as eligible voters in the general assembly. MVP.

**UC-K-05 Auditor terms** – Actor: Präsidium. Flow: the general assembly elects at least two auditors (§ 5 (5) VerG) → term recorded per person with start, planned end, fiscal years to audit and the resolution of the election → role `rechnungspruefer` suggested for the term, switched on and off by a person → reminder before the term ends, in time for the agenda of the next general assembly. An auditor may be a member or an external person (the VerG does not require membership) and must be independent: the app refuses anyone with a Präsidium function or the role `kassier`, and warns if the person held one in a fiscal year to be audited. The VerG sets neither a maximum term nor a limit on re-election; the length comes from the settings (default 2 years) and follows the statutes. After a configurable number of consecutive terms the app shows a hint to consider a change, without blocking. If an auditor drops out before the next general assembly, the Präsidium selects a replacement by resolution (§ 5 (5) VerG). The audit report (UC-K-04) takes the auditors from the term of that fiscal year. Deadlines shown (§ 21 VerG): statement within 5 months after year-end, audit within 4 months after the statement. AC: Given fewer than two valid auditors, Then the dashboard warns; Given a Präsidium member, Then they cannot be recorded as auditor; Given an ended term, Then the person is listed for withdrawal of the role and access to finances is refused for later years; Given a re-election, Then a new term is added and the old one stays. MVP.

### Data protection
Status: proposed, not yet confirmed. The club is the controller and decides; the app provides templates, deadlines and evidence, and replaces no legal advice. Strategy: one named contact person, one record of processing activities, collect little, delete on time, answer requests and incidents within the deadline, review once a year. Basis: the exemption in Art. 30(5) GDPR does not help a club, because member administration is not occasional.

**UC-P-01 Record of processing activities** – Actor: Präsidium. Flow: the app offers generic templates for what it processes (applications and member administration, fees and payments, cash book and receipts, resolutions and meetings, inventory and loans, mail, login and audit log) → the Präsidium adjusts them and adds processing outside the app (website, chat groups, photos, courses) → approval with the real date, optionally linked to a resolution → new version, older versions stay readable → PDF export. Each entry holds the mandatory contents of Art. 30(1): controller and contact, purposes, categories of persons and data, recipients, third-country transfers with safeguards, erasure periods, general description of security measures; additionally the legal basis. Erasure periods of the app's own processing are read from the settings, not typed a second time. AC: Given an entry without purpose or legal basis, Then it cannot be approved; Given a changed retention setting, Then the affected entry is marked "prüfen"; Given an approved record, Then the PDF shows version, date and approver. MVP.

**UC-P-02 Processors and recipients** – list of external services (hosting, mail, website, chat, optional AI service) with purpose, data categories, place of processing, data processing agreement (file or link, date) and safeguards for third countries; linked to the entries of UC-P-01. An optional external service in the app, such as AI recognition, stays off until its entry is complete and a Präsidium member has released it. AC: Given an AI service without a complete entry, When someone tries to switch it on, Then the app refuses and names what is missing. MVP.

**UC-P-03 Data subject requests** – Actor: contact person. Flow: request recorded (access, rectification, erasure, restriction, portability, objection, withdrawal of consent) with the date received → identity checked → deadline of one month shown (Art. 12(3)) → reminder 7 days before → answer recorded. For access, the app compiles the export of the person's data, including a statement that internal notes exist. Erasure respects retention duties (UC-M-07) and gives the reason when data has to stay. An extension by up to two months needs a reason and a notice to the person within the first month. AC: Given a request received on 2027-01-10, Then the deadline shown is 2027-02-10; Given an erasure request with bookings inside the 7-year period, Then the bookings stay and the answer names the reason. MVP.

**UC-P-04 Data breach register** – Actor: any Präsidium member. Flow: record what happened, when it became known, data and persons affected, consequences, measures → risk assessment by a person → if a risk is likely: notification to the data protection authority within 72 hours after it became known, with a countdown and the required details as text to copy; if a high risk is likely: also inform the persons → every breach stays documented, with the reason when nothing was reported. The app never reports on its own. AC: Given a breach known since Friday 18:00, Then the deadline shown is Monday 18:00; Given the decision "no report", Then a reason is mandatory. MVP.

**UC-P-05 Consents and privacy information** – the privacy information (UC-D-02) and consent texts are versioned; every consent stores version and time. Members see and withdraw their consents in self-service (UC-M-06); a withdrawal informs the contact person, for example so that photos are taken down. AC: Given a withdrawn photo consent, Then the member list shows it at once and the contact person gets a mail. MVP.

**UC-P-06 Yearly review** – once a year the contact person gets a checklist: record, processors, user accounts and roles, due deletions, open requests, privacy information, backup restore test. Completion is stored with user and date. The checklist also holds a short assessment, with reasons, of whether a data protection officer or an impact assessment is needed; new processing such as AI recognition or youth work is assessed separately. AC: Given a review older than 12 months, Then the contact person is reminded and the dashboard shows it. Later.

### Help
Status: proposed, not yet confirmed. Built once the features above are complete.

**UC-H-01 In-app help** – every page has a help button that opens the matching article; a help page lists and searches all articles allowed for the user's role. Articles are one Markdown file each in the repo (title, roles, page, order, optional video), in German, with screenshots from invented data; adding a file is enough, no code change. A club can mount its own additional articles without changing the image. AC: Given a new article file, When the app is built, Then it appears in list, search and on its page; Given a page without an article, Then the CI check fails. After the MVP features.

**UC-H-02 Help videos** – no single long video: one short clip (about 1 to 2 minutes) per task, plus a playlist as an introduction. Each clip is produced from a script in the repo: a browser run against a test instance with invented data, with German subtitles and optional narration. When the interface changes, only the affected clip is rendered again; a new feature adds a script. Videos are served by the app itself, without third-party players. AC: Given a changed page, When its script runs again, Then the clip is replaced and no other clip changes; Given any clip, Then it has subtitles and shows no real personal data. After UC-H-01.

### Cross-cutting
- Audit log for every change to personal or financial data (user, time, old and new value), append-only with hash chain.
- Mails through a job queue with retry; every mail stored as sent.
- German UI, mobile-first. Settings per club: name, logo, IBAN, fee categories, dunning levels, mail texts.
- Go-live gates for the online application (UC-M-01/02): an end-to-end test mail through the app's outbox arrived and SPF, DKIM and DMARC of the sender domain pass; the app's privacy information is approved by the Präsidium (UC-D-02); the framework resolution delegating admission exists (club's responsibility).

### Open
- Record of processing activities (Art. 30 GDPR): kept by the club outside the app until UC-P-01 exists; the entry "member admission and administration" is needed before the online application goes live.
- The PDF application form on the club website still says the fee is paid after admission; adjust it to "effective on receipt of the first fee" (club website, separate).
- Link from the club website to the online application (separate integration).
- Automatic website (WordPress) account on admission (UC-M-10, later).

