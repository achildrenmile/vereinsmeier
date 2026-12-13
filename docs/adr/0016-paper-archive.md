# ADR 0016: Paper archive

Status: accepted (2026-12-13), to be confirmed by the Präsidium. Requirement: UC-T-06.

## Context

The club folder holds resolutions, minutes, receipts, applications, contracts and letters on paper. They are scanned in batches. The tool suggests what each document is; a person decides. Applications and letters hold personal data of third parties and former members, and uploads are an attack surface.

## Decision

### Flow and tables

- `ArchiveBatch` (a folder), `ArchiveScan` (an uploaded file, stored unchanged under a key built from its SHA-256; the hash is unique, so the same file is read once), `ArchivePage` (recognised text per page), `ArchiveDocument` (a page range of a scan with a suggestion and, once filed, the values a person confirmed).
- Nothing is filed by the app. Every document needs a request from a person with type, title and, for resolutions, minutes and receipts, a date. A document the rules call unclear is in the question queue; the same request answers it. The scan is never changed; filed documents point to it with their page range.
- Only types that need a place elsewhere create records there: resolutions (register), receipts (receipts area). Minutes, applications, contracts, letters and others stay documents of the archive.

### Classification (explainable rules)

- Text is folded (lower case, umlauts written out). Each type has a few weighted phrases ("Beschlussprotokoll" 4, "Tagesordnung" 2, "sehr geehrte" 3, and so on). The type with the most points wins if it has at least 4 points (`ClearScore`) and leads the second by at least 2 (`ClearMargin`); with less it is "few hints", with a second type of 2 or more points inside the margin it is "contradiction".
- Dated types (resolution, minutes, receipt, contract, letter) are also unclear without a date or with several competing dates in the first ten lines. A date marked with "Datum", "vom", "am" wins. Future dates and impossible dates are ignored.
- The reasons are the names of the rules that fired; they are shown next to the suggestion and are the only result that leaves the rule code besides type, date, title and members whose full names stand in the text.
- Splitting: a blank page separates; a page whose first lines hold a beginning ("Protokoll", "Rechnung", "Sehr geehrte") starts a document unless it says it continues ("Seite 2", "- 2 -"). A person can split at any page and join with the next document; both classify again from the stored text.

### Historic resolutions

- A resolution filed from the archive is a normal `Resolution` with `Historic = true`. Its `Date` is the original date, `EnteredAt` and `EnteredBy` are the day and person of the entry, `ArchiveDocumentId` leads to the scan, `OriginalNumber` keeps the number on the paper as text.
- It has a series of its own per body, counted up without gaps under an advisory lock (label `P-Ü-001`, `GV-Ü-001`; unique index on body and number for taken-over entries). The numbering of the current register (`P-2026-003`) ignores them, so it stays gapless, also when a taken-over resolution is dated in the current year.
- The "first resolution date" that decides whether offices and auditor terms need a resolution ignores taken-over resolutions: the register as a living record still starts at its first own entry.
- A taken-over resolution never decides something of today. It has the old date and was entered by one person without votes, quorum or conflict check, so admission, rejection, ending a membership, change of the member type, takeover and the link to cash entries refuse it. One rule does this: other modules fetch a resolution only through `ResolutionLookup.FindAsync(db, id, ResolutionUse...)`, where `Decision` refuses taken-over entries and `HistoricalSource` allows them. `HistoricalSource` is used only where an old decision is the real source: terms of office, election of auditors, reports to the authority about them, the framework resolution and the record of processing. A test fails for any other direct lookup, so a new caller has to choose. The resolution list of the API leaves them out unless `?historic=true`, which only those pages send.
- The date of the decision cannot lie in the future. Nothing is backdated: the entry says plainly when it was entered.

### Receipts

- The year of the receipt decides, with the fiscal years closed in the cash book: for a closed year the receipt is filed as confirmed, without a cash entry and without a bank link, so no booking is created in a closed year. For an open year it goes to the receipts inbox with the confirmed values as suggestion; the Kassier books it as usual. In both cases the receipt gets a file of its own that holds only the pages of the document: a whole file is copied as it is; from a part of a PDF a picture copy is made (see "Cutting a file" below). If that does not work, the filing is refused with the advice to scan the receipt alone or file it in the receipts inbox. The Kassier therefore never reads the other documents of the scan. The receipt gets a neutral file name; the hash is the hash of the new file.

### Access and retention

- All endpoints are for the Präsidium (president and vice presidents). The Kassier alone, auditors and members have no access. The recognised text, scans and titles are never in logs; text and titles are redacted in the audit log; the page text is deleted when the last document of the scan is filed or discarded. If every document of a scan is discarded, the scan goes too.
- Retention in years from the later of document date and filing day, per type, configurable (`Club:Archive`): resolutions and minutes permanent; applications 3; letters 3; other 3; contracts 7. Receipts follow the receipts area. The daily job deletes applications, letters and other documents that are due, unless a person linked to them is still a member or applicant. Contracts only show as due; a person deletes them.
- Anonymising a member (under the archive lock, which is taken before the first save of the transaction, like on every path that later needs the audit lock: archive first, audit last; so filing, discarding and anonymising never wait for each other in a circle) removes the member from every document, suggestions included, also from discarded ones; replaces the title of every remaining document linked to the member and the file name of its scan; and removes the pages of applications that belong to that member alone, and of discarded documents that named the member, from the stored scan (see "Cutting a file"). If that is not possible, the application stays as an open task for the Präsidium (`RemovalPending`): the overview shows it, a mail reminds weekly, the daily job tries again, and the Präsidium can delete the whole scan with its documents. It is never silent. Letters and contracts keep their pages until their retention ends. Undecided documents that suggested the person keep nothing of the recognised text and become questions. Member export lists the filed documents with type, date, title, filing day and retention.
- Cutting a file. Pages leave a stored scan in one place (`ArchiveReduction`), whatever the reason: anonymisation of a person, the end of a retention period (daily job), deleting a document by hand, and discarding. Cutting pages out of the PDF object graph is not safe (pages share fonts, resource dictionaries and content streams; forms, stamps and comments of the kept pages get lost), so nothing of the old file is copied. The kept pages are drawn one after the other by a local renderer (poppler's `pdftoppm`, a separate program with address-space and time limits, annotations and form fields included, at about 250 dpi) and a new PDF is built from these JPEG pictures alone (page size and proportion kept). A cut file is therefore a picture copy: the text layer is gone, the recognised text lives in the database for as long as documents are undecided. The new file has a new hash and a new key; the audit entry of the scan keeps the hash of the file before and after. If a page cannot be drawn, or comes out empty although its recognised text says it is not, nothing is changed and the pages stay as an open task. The scan size of a copy stays below the file limit. A document leaves the database only together with its pages: an application whose retention ended and whose pages cannot be cut out now becomes the same open task and is tried again every day; deleting by hand is refused until it works. When every document of a scan is decided, the pages of discarded documents are cut out, and the person is told when discarding that this is final.
- Files to delete. The storage key of every file that is not needed any more (old scan, removed scan, a receipt copy of a failed filing) is written to the table `archive_file_deletions` in the same transaction as the change. After the commit the file is deleted directly; the daily job deletes what is still there, until it is gone. A file that failed on three days is an open task for the Präsidium, like a page that cannot be removed. Nothing is forgotten when a delete fails or the process stops between commit and delete.
- Undecided documents have no time limit and are never deleted without a person. A batch that waits for more than 30 days (`Club:Archive:OpenReminderDays`) is shown in the overview and reminded of by mail once per period, without names.
- The scan stays as long as one document of it is kept. Documents with different retention should be scanned apart; the upload page says so, and every document shows how many others share its scan.
- Titles of archive documents (suggested and confirmed, all types) are redacted in the audit log, which cannot be erased: titles of applications, letters and others often name third parties. The audit log shows the id, the type of change and that the title changed.

### Safe processing

- Limits (`Club:Archive`): file 25 MB (hard ceiling 50 MB, also the request limit), 60 pages per file, 50 files and 400 pages per batch, 200 files waiting overall, 50 million pixels per picture. Content is sniffed (PDF, JPEG, PNG; HEIC is refused); the file name is cleaned and never part of a path.
- A PDF is never opened in the server process. A second process of the same program (`archive-pdf`) with a heap limit and without configuration returns the page count, then the text layer or the picture of one page. Pictures go to the local text recognition of the receipts (same limits for time, memory and parallel runs). Whole scan: 10 minutes.
- A worker takes one scan at a time with a single SQL statement (`FOR UPDATE SKIP LOCKED`) and a claim token. A claim older than 15 minutes (restart, crash) is given back; after 3 tries a scan is marked failed with a fixed reason and waits for a person (try again, or remove). The result is only written while the claim is still held, so a scan is never processed twice. A broken file never stops the loop.

## Consequences

- Without text recognition (off by default outside the image) only PDFs with a text layer get suggestions; everything else becomes a question.
- Recognition through an external service (UC-T-05) is not part of this and sends nothing anywhere.
- The migration `PaperArchive` adds four tables and columns on `resolutions`.
