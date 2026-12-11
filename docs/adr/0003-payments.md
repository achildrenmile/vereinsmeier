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
