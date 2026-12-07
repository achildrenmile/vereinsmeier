# ADR 0003: Payments

Status: accepted (2026-12-07)

- No payment provider, no SEPA direct debit (later option).
- Fee notice by mail with PDF and EPC QR code (EPC069-12, version 002, SCT), structured reference per claim.
- Payments come in by bank statement import: CAMT.053 (ISO 20022) first, bank CSV with a column mapping as fallback. Matching: reference, then amount plus name; the rest goes to a manual queue. Bank transaction IDs prevent double import.
- Dunning levels are configurable; termination is only suggested, the Präsidium decides by resolution.
