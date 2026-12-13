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
- Config `Receipts:Ocr`: `Enabled` (default false; the image sets `Receipts__Ocr__Enabled=true`), `Command`, `Languages`, `PageSegmentationMode`, `TimeoutSeconds` (30), `MaxParallel` (2), `MaxPixels` (50,000,000), `TempPath`.
- Time-boxed: the time covers waiting for a slot, reading the PDF and recognition. The process is killed after the timeout or when the request is cancelled, and the slot is free only once it is gone; any failure is logged and the receipt is stored without recognised values. OCR runs only if subject/note leave a field open, and only for new files (not duplicates).
- PDFs: the text layer (PdfPig, Apache-2.0) is used if present; scanned PDFs pass their largest page-1 image to Tesseract. No PDF rasteriser is shipped (Poppler and Ghostscript are GPL/AGPL), so vector-only PDFs without text layer get no recognition.
- PDFs are read in a second process of the app itself (`dotnet Vereinsmeier.Api.dll pdf-content`, PDF on standard input), because the library can neither be cancelled nor limited. It has a heap limit of 384 MB and does not see the configuration. Plan memory for `MaxParallel` such processes in every container that stores receipts (API and worker).
- Pictures above `MaxPixels`, or whose size cannot be read from the header, are stored but not recognised.
- HEIC is not readable by Tesseract/Leptonica and is skipped on the server; the sender can still give values in the subject. See "HEIC photos" below for how the web upload and mail senders are served.
- Parsing (`ReceiptRules.FromOcrText`): amount from total lines (SUMME, Gesamt, zu zahlen, Endbetrag, …; tax, net, given and change lines ignored), else the largest amount on a line with EUR/€; date dd.mm.yyyy or dd.mm.yy, not in the future and at most two years old, a line with "Datum" preferred; supplier is the first name-like line at the top.

## Receipt files and mailbox (amended 2026-12-12)

- The type of a receipt (JPEG, PNG, HEIC, PDF) comes from its content, never from the sender or browser. It is checked again on download, also for older entries; a file of another type is delivered as `application/octet-stream`.
- Every message is handled on its own. If its content is the reason for a failure, it moves to `Mail:ReceiptFailedFolder` and the sender gets a note; the other messages go on. If database, storage or mail server are away, messages stay in the inbox and are tried again. Messages that failed before come last. If the folder cannot be created, the message stays in the inbox; a failed message is never deleted.
- Size and sender are read before the message. Messages above `Mail:ReceiptMaxMessageMegabytes` are not loaded; after `Mail:ReceiptMaxAttachments` files the rest is not read, and the sender is told.
- Each message is answered once, automatic messages (`Auto-Submitted`) never, and one address gets at most 30 answers a day.
- **Verified senders.** If the own mail server writes `Authentication-Results` (RFC 8601), set `Mail:ReceiptAuthServId` to the name it uses there (the first word of that header in a received mail). Then only its topmost header counts and must confirm the sender's domain by DMARC, or by DKIM or SPF for the same domain; other messages go to the failed folder without an answer. The mail server must remove headers of outsiders that carry its own name. Without the setting the list of senders is the only check, and the worker reminds of it at start. In both cases a mail never books anything: a Kassier confirms every receipt.

## Category suggestion (amended 2026-12-13)

- The receipt page suggests a category for a pending receipt from earlier receipts of the same supplier. Local only: a query on the club's own database, no outside service, nothing stored (computed when the Kassier looks, so it follows later corrections; no new column).
- Evidence: receipts that are confirmed and whose booking is an approved expense line in the cash book. The category of the line counts, not the one typed at the receipt, because it may have been corrected afterwards. A receipt whose lines (a bank line split in parts) carry different categories is ignored. Receipts without a booking yet, fee payments and income are no evidence.
- Supplier match: the name is normalised (case, umlauts and accents, punctuation, "GmbH", "KG", "&" and similar removed); at least three characters must remain. The sender address of a mail is **not** used: it is the club member who photographed the receipt, not the supplier.
- Decision: the category with at least three quarters of the usable earlier receipts. One earlier receipt is enough, two that disagree are not (nothing is suggested), 3 of 4 is. Bookkeeping categories (Mitgliedsbeiträge, Kursgebühren, Nicht zugeordnet, Umbuchung) are never suggested. Categories are free text in the cash book (there is no list with open or closed entries), so "wrong kind" means exactly these and income lines.
- The page shows the suggestion under the field with its source ("wie beim Beleg vom 03.12.2026 (Baumarkt Muster), 3 von 3 früheren Belegen dieses Lieferanten") and a button "Übernehmen"; the field is never filled by itself. The endpoint only reads. Confirming a receipt is unchanged: the category is what the Kassier sent, it moves to a booking only where the line is "Nicht zugeordnet", and approvals of the booking (four-eyes principle) are not touched.

## HEIC photos (amended 2026-12-13)

Question: can receipts in HEIC (iPhone default) be read by text recognition?

**Server side: not done.** A decoder would be libheif (LGPL-3.0) with an HEVC decoder behind it (libde265, LGPL-3.0; or ffmpeg, LGPL/GPL). Licence of the library is manageable for an MIT project (dynamic linking, notice and source offer in the image), but HEVC is covered by patent pools (Access Advance, Via LA and others) and the free decoders say that they carry no patent licence. A public image that ships an HEVC decoder is a distribution of such a decoder, and the project has no clarity or budget to settle that. A decoder is also a large parser for foreign files in a chiseled, read-only image. So there is no clean server-side way; nothing was added, and nothing of this kind is to be added without a written clearance. Should it ever be, the rule stays: foreign pictures are decoded only in a separate process with limits (time, memory, no configuration), like PDF files today (`pdf-content`), never inside the API process.

**Web upload: the phone converts.** The upload page (`receiptImage.ts`) recognises HEIC by content (not name or type), lets the browser decode it (`createImageBitmap`), draws it on a canvas (white background, long edge at most 4096 px, upright) and uploads a JPEG (quality 0.92) under the same name with `.jpg`. Safari decodes HEIC itself; browsers that cannot show an error with the way out (take the photo as JPEG: iPhone Settings > Camera > Formats > Most Compatible, or upload with Safari). The converted JPEG is what is filed: the original stays on the phone. It carries no EXIF data. Nothing goes to a third party and no library is added. Reported behaviour of iOS Safari, **not verified here**: for a file input with `accept="image/*"`, Safari hands over a JPEG for photos from the library, and a photo taken with `capture` is a JPEG as well. The code works either way.

**Mail: a hint.** A HEIC attachment is filed as before, without recognition. If amount or supplier stay open, the reply mail says so once and tells how to send JPEG or to write supplier and amount in the subject.
