# Use cases

Priority: MVP / later. Paragraph references (§) refer to typical statutes of an Austrian association; the actual rules are configurable.

### Members
**UC-M-01 Application** – Actor: prospect (web form) or Präsidium (paper form). Flow: data entered (name, address, email, phone, call sign optional, birth date, category, proof for exemption, privacy consent) → status *applied* → notification to Präsidium. Errors: duplicate email; missing consent. AC: Given an application, When saved, Then status is *applied* and no fee is charged before admission. MVP.

**UC-M-02 Admission by resolution** – Actor: Präsidium. Flow: open applications listed → admission resolution (UC-B-02) → status *member* (ordinary or supporting) with entry date → welcome mail. AC: Given no resolution, Then the status cannot become *member*. MVP.

**UC-M-03 Fee category and exemption** – configurable categories, e.g. single EUR 30, family EUR 40 (one household, several persons), free for under 18 (by birth date), pupils from 18 and students with proof and expiry date. AC: Given a student proof that expires, When the next fee run starts, Then the member is charged the normal fee and the Kassier is warned 30 days before. MVP.

**UC-M-04 Change of status** – supporting to ordinary and back only by resolution; history kept. MVP.

**UC-M-05 Exit and termination** – voluntary exit (date), termination for arrears (§ 9.4, after 2 months) or by Präsidium (§ 9.5): the tool *suggests*, a resolution decides, a letter is generated. AC: Given 2 months of arrears, Then the member appears on the termination list, and nothing ends automatically. MVP.

**UC-M-06 Self-service** – member sees and corrects contact data, sees fee status and loans, downloads GDPR export. MVP.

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

### Cross-cutting
- Audit log for every change to personal or financial data (user, time, old and new value), append-only with hash chain.
- Mails through a job queue with retry; every mail stored as sent.
- German UI, mobile-first. Settings per club: name, logo, IBAN, fee categories, dunning levels, mail texts.

