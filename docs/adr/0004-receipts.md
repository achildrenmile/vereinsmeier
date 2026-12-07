# ADR 0004: Receipts by mail

Status: accepted (2026-12-07)

- A dedicated mailbox (IMAP) is polled by the worker. Only whitelisted senders are processed; others are logged and ignored.
- Attachments (JPEG, PNG, HEIC, PDF) are stored with their SHA256; a known hash is a duplicate.
- OCR (Tesseract) and optional extraction by a configurable LLM endpoint produce a suggestion (date, amount, supplier, category, matching bank line). The tool never books on its own; a Kassier confirms.
- Storage: S3-compatible object store; the database holds metadata only.
