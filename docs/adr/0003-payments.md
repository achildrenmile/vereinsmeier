# ADR 0003: Payments

Status: accepted (2026-12-07)

- No payment provider, no SEPA direct debit (later option).
- Fee notice by mail with PDF and EPC QR code (EPC069-12, version 002, SCT), structured reference per claim.
- Payments come in by bank statement import: CAMT.053 (ISO 20022) first, bank CSV with a column mapping as fallback. Matching: reference, then amount plus name; the rest goes to a manual queue. Bank transaction IDs prevent double import.
- Dunning levels are configurable; termination is only suggested, the Präsidium decides by resolution.

## Addendum: bank CSV and manual payments (2026-12-11)

- **CSV column mappings live in configuration** (`Club:BankCsvFormats`, list of `BankCsvFormat`), not in a database table: a club has one or two banks whose export format rarely changes, and it is set up once by the admin together with the IBAN. Without configured formats two generic defaults are offered. Before each import the Kassier can adjust the mapping in the web app (columns are picked from the file's header) and checks a preview; the adjusted mapping is sent with the upload and not stored.
- A mapping names columns by header text or 1-based number: date, amount, counterparty name, IBAN, one or more reference/purpose columns, bank transaction id, optional debit/credit indicator; plus delimiter, decimal separator, date format, encoding (default Windows-1252; a UTF-8 BOM always wins) and lines to skip.
- Without a bank transaction id the id is a SHA-256 of date, amount, name, IBAN, text and the whole row, plus the occurrence of identical rows within the file. Re-imports and overlapping exports are therefore ignored as duplicates. CSV and CAMT ids of the same booking differ: a club should stick to one import format per account.
- Unreadable rows block the import until the Kassier fixes the mapping or explicitly chooses to skip them. Debits are imported into the cash book but never matched to fees.
- **Manual and cash payments** (`FeePayment`) keep the real payment date and the recording time (`RecordedAt`, always now) separately. Cash payments are booked into a cash account (category "Mitgliedsbeiträge", optional receipt). Bank payments without a statement line only mark the claim; the bank line comes into the cash book with the next statement import and is then linked to the recorded payment from the queue, so the claim is not paid twice.
- **Partial payments** are allowed: the claim stays open with the remaining amount; overpayment is rejected.

## Addendum: parallel requests and limits (2026-12-12)

- Everything that books takes the Postgres advisory lock 7300830: shared for payments, assignments, receipts and cash lines, exclusive for imports, new accounts and the closing of a year. Within it the bank line and then the claim are locked as rows and read again, so the outstanding amount and the state of the year are current when they are checked. Order of locks: admission, bookings, receipt, bank line, claim, audit log.
- A credit can only be assigned to an open claim. If the year of its cash book line is closed, the claim is marked as paid and the line stays as it is.
- The category "Umbuchung" takes a line out of the statement. An expense above the approval threshold that gets or loses it becomes a draft again and needs the approval of a person other than the one who changed the category (`CashEntry.CategoryChangedBy`).
- Amounts have at most two decimals and are at most 9,999,999.99; years are between 1900 and 2200.
- CAMT.053 files: at most 20 MB and 10,000 entries, no document type declaration. CSV files: at most 5 MB, 10,000 rows and 500 columns. Transaction ids above 200 characters are replaced by their hash.

## Addendum: corrections and safer matching (2026-12-25)

- Matching looks at all claims, members and recorded transfers, not only at open claims: a paid claim or a second member of the same name is a reason to leave the credit in the queue. The reason is computed when the queue is shown and not stored.
- **Corrections never delete.** Taking back an assignment, marking a credit as "no fee" and taking that back each add a `PaymentCorrection`; a voided cash line has the status `Voided` and a voided `FeePayment` keeps `VoidedAt`, `VoidedBy` and `VoidReason`. A voided state was chosen over a counter-entry: the statement would otherwise show income and expense that never existed. `CashEntry.PreviousCategory` holds the category to restore.
- Approvals for a voiding are `ExpenseApproval` rows with a negative round, so they never mix with those of the expense.
- **CAMT ids:** without a reference of the bank, the id is the end-to-end id of the payer together with day and amount, because a standing order may repeat it. Lines stored under the former id are still recognised if day and amount agree.
- The same booking has different ids in CSV and CAMT. Lines that look like stored ones (day, amount, other party) are therefore reported, and nothing is stored until a person decides.
- Lines imported before a main account existed are not booked afterwards.
