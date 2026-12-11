# ADR 0004: Receipts by mail

Status: accepted (2026-12-07)

- A dedicated mailbox (IMAP) is polled by the worker. Only whitelisted senders are processed; others are logged and ignored.
- Attachments (JPEG, PNG, HEIC, PDF) are stored with their SHA256; a known hash is a duplicate.
- Suggestion v1: date, amount and supplier from the mail subject or upload note ("Baumarkt 12,90"), plus a unique bank debit with the same amount within 10 days. The tool never books on its own; a Kassier confirms.
- OCR (amended 2026-12-11): when a new receipt is stored, text recognition fills the suggestion fields the sender left empty; values from subject or note are never overridden. Recognised fields are flagged (`Suggested*ByOcr`) and shown as "erkannt" in the confirmation view. LLM extraction is still a later step behind the same fields.
- Whitelisted senders get a short reply; unknown senders get none (no backscatter). Processed mails move to a folder.
- Storage v1: files on a persistent volume (`Storage:Root`), `inbox/` until confirmed, then `archive/YYYY/YYYY-MM-DD_supplier_amount.ext`. The database holds metadata only. S3 can replace it behind `IFileStore`.

## OCR (amended 2026-12-11)

- Engine: Tesseract (Apache-2.0) as a separate process (`tesseract <file> stdout -l deu+eng --psm 4`), behind `IReceiptOcr` so tests use a fake. The runtime image ships the binary with German and English data (no OSD); the image stays chiseled, non-root and works with a read-only root file system as long as `TMPDIR` (default `/tmp`) is writable.
- Config `Receipts:Ocr`: `Enabled` (default false; the image sets `Receipts__Ocr__Enabled=true`), `Command`, `Languages`, `PageSegmentationMode`, `TimeoutSeconds` (30), `MaxParallel` (2), `TempPath`.
- Time-boxed: the process is killed after the timeout; any failure is logged and the receipt is stored without recognised values. OCR runs only if subject/note leave a field open, and only for new files (not duplicates).
- PDFs: the text layer (PdfPig, Apache-2.0) is used if present; scanned PDFs pass their largest page-1 image to Tesseract. No PDF rasteriser is shipped (Poppler and Ghostscript are GPL/AGPL), so vector-only PDFs without text layer get no recognition.
- HEIC is not readable by Tesseract/Leptonica and is skipped; the sender can still give values in the subject.
- Parsing (`ReceiptRules.FromOcrText`): amount from total lines (SUMME, Gesamt, zu zahlen, Endbetrag, …; tax, net, given and change lines ignored), else the largest amount on a line with EUR/€; date dd.mm.yyyy or dd.mm.yy, not in the future and at most two years old, a line with "Datum" preferred; supplier is the first name-like line at the top.
