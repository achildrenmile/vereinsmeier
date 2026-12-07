# ADR 0004: Receipts by mail

Status: accepted (2026-12-07)

- A dedicated mailbox (IMAP) is polled by the worker. Only whitelisted senders are processed; others are logged and ignored.
- Attachments (JPEG, PNG, HEIC, PDF) are stored with their SHA256; a known hash is a duplicate.
- Suggestion v1: date, amount and supplier from the mail subject or upload note ("Baumarkt 12,90"), plus a unique bank debit with the same amount within 10 days. OCR or LLM extraction is a later step behind the same suggestion fields. The tool never books on its own; a Kassier confirms.
- Whitelisted senders get a short reply; unknown senders get none (no backscatter). Processed mails move to a folder.
- Storage v1: files on a persistent volume (`Storage:Root`), `inbox/` until confirmed, then `archive/YYYY/YYYY-MM-DD_supplier_amount.ext`. The database holds metadata only. S3 can replace it behind `IFileStore`.
