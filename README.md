# vereinsmeier

Web-based club management for Austrian associations (Vereine nach VerG 2002): members, fees and dunning, cash book, receipts, Präsidium resolutions and general assembly, inventory.

Status: **early development**, not ready for real data.

## Features (MVP, in progress)
- **Members**: ordinary and supporting members, families, application → admission by resolution, fee categories with exemptions and proof expiry, exit and termination suggestions, self-service, GDPR export and deletion.
- **Fees and dunning**: yearly fee run with PDF notice and EPC QR code ("Zahlschein-QR"), bank statement import (CAMT.053, CSV), automatic matching, configurable reminder levels.
- **Cash book**: bank and cash accounts, income/expense statement, four-eyes approval, year-end export for auditors.
- **Receipts**: send a photo to a receipt mailbox; the tool stores it, detects duplicates, suggests date, amount, supplier (from the subject or by OCR with Tesseract) and matching bank line; a human confirms.
- **Resolutions and GA**: meetings with quorum check, resolution register, GA invitation with notice period, motions, minutes.
- **Offices and authority**: terms of the Präsidium with appointment, resignation and end, reminders for elections and the general assembly, prepared reports to the association authority with deadlines.
- **Inventory**: items with photo, locations, loans to members, maintenance log, QR labels.
- **Data protection**: record of processing activities with approved versions, processors, data subject requests with deadlines, breach register, versioned privacy information.

## Stack
.NET 10 (ASP.NET Core minimal APIs, EF Core, PostgreSQL), React + Vite + TypeScript, OpenID Connect (Keycloak), MailKit, PDFsharp-MigraDoc, QRCoder. One container image; API and background worker are the same binary (`VM_ROLE=api|worker`).

## Development
Requirements: .NET 10 SDK, Node 22+, Docker.

```bash
docker compose -f deploy/dev/compose.yaml up -d   # Postgres, Keycloak, Mailpit, GreenMail
dotnet test
dotnet run --project src/Vereinsmeier.Api
cd frontend && npm install && npm run dev
```

Seed data is fake. Never commit real member data.

### Adding an endpoint
Every endpoint has one line in `tests/Vereinsmeier.Tests/EndpointAccessTable.cs` with its route, method and who may call it. The tests fail if an endpoint is missing there, no longer exists or has no authorization rule, and they call every endpoint with every role and without login.

1. Give the endpoint or its group a rule: `RequireAuthorization(Policies...)`, or `AllowAnonymous()` if it is public.
2. Add the line, e.g. `new("/api/things/{id:guid}", "GET", Praesidium),`. The route is written as in the code, without a slash at the end. Take the access from the use case, not from the code.
3. Keep the table sorted by route, then method; a wrong place is reported. After a merge conflict keep the lines of both sides.
4. If no kind of access fits, add one with its roles to `Access` in the same file.
5. If access depends on the record (own data, fiscal year), add a test for that as well; the table covers roles only.

`dotnet test --filter "FullyQualifiedName~EndpointAccess"` runs these tests.

### Tests with a database
`PostgresFixture.NewDatabase("x")` returns a migrated database, connected with the limited account of the app. Use it for every test of the app, so that missing rights are found before operation. `pg.Owner(...)` is for migrations and for what the app must not be able to do.

### Configuration
Club values (`Club:*`) are defaults; the Präsidium can override name, IBAN, fees, dunning levels and mail texts in the app ("Einstellungen"). Mail delivery goes through an outbox sent by the worker (ADR 0007). Mail settings (environment variables use `__`, e.g. `Mail__SmtpHost`):

| Key | Default | Meaning |
|---|---|---|
| `Mail:SmtpHost`, `Mail:SmtpPort`, `Mail:SmtpUser`, `Mail:SmtpPassword` | –, 587 | SMTP server (password as secret) |
| `Mail:FromAddress`, `Mail:FromName` | – | Sender |
| `Mail:HeloDomain` | domain of `FromAddress` | EHLO/HELO name |
| `Mail:TimeoutSeconds` | 60 | Timeout per SMTP connect/command |
| `Mail:OutboxMaxAttempts` | 8 | Attempts before a mail is marked failed |
| `Mail:OutboxRetryBaseSeconds` | 60 | First retry delay, doubled per attempt (max. 6 h) |
| `Mail:OutboxPollSeconds` | 15 | Worker poll interval |
| `Mail:ReceiptFailedFolder` | `Fehlerhaft` | Mailbox folder for receipt mails that could not be processed; somebody should look at it now and then |
| `Mail:ReceiptMaxMessageMegabytes`, `Mail:ReceiptMaxAttachments` | 50, 20 | Larger receipt mails are not loaded; more attachments are not read |
| `Mail:ReceiptAuthServId` | – | Name of the own mail server in its `Authentication-Results` header, e.g. `mx.example.org`. Recommended: then only senders confirmed by that server count (ADR 0004) |
| `Receipts:Ocr:MaxPixels` | 50000000 | Larger pictures are stored without text recognition |
| `Recognition__ApiKey` | – | **Secret.** Key of the Claude API for the optional image recognition (UC-T-05, ADR 0017). Without it the function stays off. Never commit it |
| `Recognition:Model` | claude-haiku-5-5 | Model, without date suffix |
| `Recognition:DailyImageLimit`, `Recognition:MonthlyCostLimit` | 50, 5 | Images per day and US dollars per month; nothing is sent beyond them |
| `Recognition:InputPricePerMillion`, `Recognition:OutputPricePerMillion` | 0.10, 0.50 | US dollars per million tokens, for the cost limit; check the provider's price list |
| `Recognition:BaseUrl`, `Recognition:TimeoutSeconds`, `Recognition:MaxAttempts` | api.anthropic.com, 60, 2 | Destination (only tests change it), timeout and requests per release |
| `RateLimit:TrustedProxies` | – | Addresses or networks (CIDR, comma-separated or as list) of the reverse proxy that connects to the API. Recommended: only from there the header `CF-Connecting-IP` is accepted as client address; the app reminds of a missing value at start |
| `RateLimit:PerMinute` | 300 | Requests per user, or per client address without login |
| `RateLimit:ApplicationsPerHour`, `RateLimit:ApplicationsPerDay` | 5, four times the hourly value | Submissions of the public form per client and hour, and per network and day |
| `RateLimit:ConfirmationsPerHour` | 60 | Requests with the links from mails per client |
| `Mail:CircularMailsPerHour` | 100 | Circular mails per hour; set it below the limit of the mail provider (ADR 0013) |
| `Mail:CircularTestMailsPerHour` | 10 | Test mails of circular mails per account and hour |
| `Mail:CircularAttachmentsMaxMb` | 5 | All attachments of one circular mail together (at most 25) |
| `RateLimit:MailPreferencesPerHour` | 60 | Requests per address and hour to the links that switch circular mails off |
| `ConnectionStrings:Migrations`, `Db:AppRole`, `Db:RequireLimitedAccount` | – | Separate database accounts for migration and operation, see [hardening.md](docs/operations/hardening.md#2-database-one-account-to-migrate-one-to-run) |
| `Club:SettingsCacheSeconds` | 30 | Cache for the settings stored in the app |
| `Club:PersonalDataRetentionMonths` | 12 | Months after the exit (rejected applicants: after the rejection resolution; external auditors: after the last day of the last term) after which the daily worker job anonymises the person (ADR 0005, ADR 0009). `0` means: as soon as the day has passed. Open fee claims, unreturned items, open data subject requests and running terms block it. Environment only, not in "Einstellungen"; a shorter value also applies to people whose period has already passed, at the next daily run. The record of processing (Datenschutz) quotes the value in force |
| `Club:FinancialRetentionYears` | 7 | Years after the end of the calendar year that bank lines and cash entries of anonymised members stay unchanged (§ 132 BAO). Values below 7 count as 7 |
| `Club:Takeover:RetentionDays` | 90 | Staged data from old member lists is deleted this many days after the last import (ADR 0010) |
| `Club:Takeover:WarningDays` | 14 | The app warns this many days before that deletion |
| `Club:Takeover:CompletionDays` | 14 | Validity of the personal link for completing the own data |
| `Club:Takeover:StatutesText`, `StatutesTextVersion` | see `TakeoverModel.cs` | Declaration on that link; change the version with the text |
| `Club:Offices:Functions` | Präsident, Vizepräsident, Schriftführer, Kassier | Functions of the Präsidium with `Name`, `Seats` and the suggested login `Role`; editable in the app (ADR 0012) |
| `Club:Offices:TermYears`, `AssemblyYears`, `ReminderDays` | 5, 5, 120 | Length of a term, years between general assemblies (at most 5), days a reminder comes before |
| `Club:Offices:ReportDetailMonths` | 6 | Months after which place of birth and address of a report that is still open are deleted (1 to 24) |
| `Club:Offices:ResignationNeedsSuccessor` | `true` | A resignation takes effect only with a successor |
| `Club:Offices:RegisterNumber` | – | Number in the register of associations (ZVR-Zahl) for reports |
| `Club:Tasks:RetentionMonths` | 24 | Done and dropped tasks without a resolution are deleted after this time; editable in the app (ADR 0014) |
| `Club:TimeZone` | `Europe/Vienna` | Time zone (IANA name) for "today", deadlines and daily jobs, independent of the server; read at start |

### Club branding: one place
A club keeps **one directory** with its `config.json` (name, colours, logo, favicon, font, imprint and privacy links; format in [deploy/keycloak/README.md](deploy/keycloak/README.md#web-app-branding)) and the files it names. Everything else comes from it:

| Where | How |
|---|---|
| Web app (title, favicon, theme colour, logo, emblem, colours, links) | mount the directory to `/usr/share/nginx/html/club/`; the app reads `/club/config.json` first and `/config.json` (next to `index.html`) otherwise; no web server rule is needed |
| PDFs and mails (logo, emblem, primary colour, club name, privacy link) | `Club__BrandingPath=<the same directory, mounted into the API>`; the images are `branding.logo` and `branding.emblem`, the colour `branding.colors.brand` |
| Login and Keycloak mails | `python3 deploy/branding/login-theme.py <directory> --out <club dir of the theme> --env-file <file> --app-url https://…`; `--check` fails if the login has fallen behind |

Two images are possible: `branding.logo` (square, left of the club name; may have a light background; the web app rounds its corners only if the image has opaque corners, a logo with its own transparent rounded corners and border is shown as it is) and the optional `branding.emblem` (tall and narrow, about 3:5, usually with transparency, right of the name). Both are decorative (the name is text), are never cropped or stretched and have the same height. **PNG or JPEG for both**: WEBP and SVG would work in the web app but not in PDFs. 1024 px is recommended (at least 256 px; the settings page warns below that). The favicon is `branding.favicon`, otherwise the emblem, otherwise the logo. Files below `/club/` may be cached by a proxy in front of the web app (`config.json` is always revalidated): when you replace an image, give it a new file name (for example `logo-2.png`) and change the name in `config.json`; the login theme adds a content hash to its own addresses by itself (see `deploy/keycloak/README.md`, "Browser cache").

`Club__LogoPath`, `Club__PrimaryColor` and the name saved in "Einstellungen" still win where set, so existing installations do not change. A missing, unreadable or too small logo never breaks a PDF or mail; it is logged once at start and shown on the settings page. The Keycloak realm needs its own display name (it is shown in authenticator apps next to the TOTP entry).

## In-app help

Every page has a **Hilfe** button in the header that opens the article of that page; the menu entry **Hilfe** lists and searches all articles that fit the user's function (UC-H-01). Articles are Markdown files in German, one per file, in [`frontend/help/`](frontend/help). Adding a file is enough, there is no code to change:

```
---
title: Mitglieder
roles: [praesidium]      # mitglied, kassier, praesidium, rechnungspruefer (a Präsidium login also gets "kassier" articles), or oeffentlich alone
page: /mitglieder        # the route; also covers its sub-routes (/mitglieder/…); empty for a general article like "Erste Schritte"
order: 30                # position in the list
video: /club/help/x.mp4  # optional, a video of the same origin below /club/
---
```

A template is in [`frontend/help/TEMPLATE.md.txt`](frontend/help/TEMPLATE.md.txt); screenshots are WebP files in `frontend/help/img/` (invented data, small, with alt text), made by `frontend/help/tools/screenshots.mjs`.

**Pages without login** (listed in `frontend/src/PublicRoutes.tsx`) have their own **Hilfe** button, which opens the text on the page itself. Their articles have `roles: [oeffentlich]`, are written for people outside the club and link to nothing behind the login; all other articles are only shown after the login.

**CI check.** `npm run check:help` (run by CI before the build) fails if a `<Route path="…">` of `frontend/src/App.tsx` or `PublicRoutes.tsx` is not covered by an article's `page` (a public page only by a public article), if an article's front matter is wrong, or if an image is missing, has no alt text or the images together exceed 3 MB. The message names the page and prints the template. So a pull request that adds a page has to add its article. `npm test` runs the tests of the parser and the check.

**Markdown.** A small own subset (`frontend/src/help/markdown.ts`): `##`/`###` headings, paragraphs, numbered and bulleted lists, `>` tips, code blocks, bold, italic, code, links and images. The renderer builds React elements and never inserts HTML, so raw HTML and `<script>` in an article show as text; links are only internal (`/…`) or `https://` (no `javascript:`, `data:`, `http:` or `//host`), images only plain relative PNG/JPEG/WebP/GIF files (no SVG, no URLs). A general library (marked, markdown-it) would need a sanitizer on top and more code to trust, for features the articles do not use; the CSP stays unchanged.

**Articles of a club.** Files in the `help/` folder of the club directory (`/usr/share/nginx/html/club/help/*.md`, images below `club/help/` as well, referenced like `![Beschreibung](img/ablauf.png)`) are listed in the app next to the built-in ones, marked "Verein", with the same front matter. The web server lists that folder as JSON (`autoindex`, see `frontend/default.conf.template`); files are revalidated on every load like `config.json`, so a new file shows up on the next page load without a new image. A file whose front matter is wrong is skipped and named on the help page. Mounted articles are untrusted content (same Markdown rules), but **not secret: like the logo, they can be read by everybody who can reach the web address, also without login**, and the role filter only decides what is listed in the app. Do not put internal information in them.

## Layout test

`npm run test:layout` (in `frontend/`, after `npm run build`; CI runs it too) opens every page at 360, 768 and 1280 px in headless Chromium and fails on horizontal page scrolling, an action out of view, a menu entry that cannot be reached, a missing help button or an error in the browser console (UC-D-04). It needs no API, database or login: a small server answers with the invented data in `test/layout/fixtures.json` (pages without login: `public-fixtures.json`). The pages come from `App.tsx` and `PublicRoutes.tsx`, so a new page is covered without a change; a new route with a parameter needs an example address. `CHROMIUM` sets the browser binary (default `/usr/bin/chromium`), `--only /path` and `--shots <directory>` help with looking at a failure.

A page that calls something without a recorded answer only shows its error message; the test names the call at the end. To record again, start the dev stack of `deploy/dev`, the API and `npm run dev`, then in `frontend/` fill it with invented data (this empties the database; it also renews the help screenshots) and record:

```bash
node help/tools/screenshots.mjs --web http://localhost:5173 --seed <postgres container>
npm run test:layout -- --record http://localhost:5173
```

## Help clips

Short videos with German subtitles (UC-H-02, [ADR 0018](docs/adr/0018-help-clips.md)): one clip per task, about one to two minutes, produced from a script in the repository. A clip is shown in the help article it belongs to, and the page **Videos** lists them as a playlist ("Einführung" first). **The rendered clips are committed in `help-clips/` and shipped in the API image** (`/opt/vereinsmeier/help-clips`, ADR 0018), so a normal installation shows them without further setup. Without a directory of clips (a development run without the setting) the app shows no menu entry, no player and no empty frame.

**For an operator.** Nothing to do: the image sets `Help__VideosPath=/opt/vereinsmeier/help-clips`. To show your own set instead, set `Help__VideosPath` to a directory with `<id>.mp4`, `<id>.vtt` and `<id>.json` per clip (read-only is enough, mount it like the branding directory). Where an own set comes from: render it yourself (below). Mount it anywhere (for example `/help-clips`) and point `Help__VideosPath` there. The files are served to signed-in accounts only, with range requests and an ETag; a new rendering replaces a clip at once. Nothing else to configure: the web server's CSP already allows `media-src 'self' blob:`.

**A script** (`frontend/help/videos/<id>.clip.json`) is data: title, `article` (the help article it belongs to), `playlist` and `order`, the dev-realm `login`, the `start` route, `sources` (files of the pages it shows; a change makes the clip stale), `seed` (its own invented data in `help/videos/seed/`) and `steps`. Each step has the German subtitle `say` and may act: `goto`, `click`, `show`, `fill`, `select`, `check`, `upload`, with the target named by role and visible name. The subtitle file is generated from the same steps, so they cannot drift apart. `"status": "draft"` marks a script that is written down but not checked against the real pages and not rendered yet; a clip becomes `ready` only after someone has looked at its pictures. `prepare` (steps of other logins before the recording, not shown) sets up a state that a person would have caused; `zoom` is the width of the zoomed part of the page in CSS pixels (default 480). `npm run check:help` checks scripts (valid, existing article, sources and uploads exist, one task of 20 to 150 s).

**Rendering** needs a local test instance with invented data (never a real club), Chromium and ffmpeg (tools of the person who renders, not shipped, not part of the build):

```
# the dev stack of deploy/dev, the API and `npm run dev`; then, in frontend/ (--reset runs before every clip, with $CLIP_SEEDS set to the seed files that clip names; here it empties the test database and seeds it again):
node help/tools/render-clips.mjs --web http://localhost:5173 --out ../help-clips \
  --reset "cat help/videos/reset.sql help/tools/seed.sql $CLIP_SEEDS | docker exec -i <postgres container> psql -U vereinsmeier -d vereinsmeier -v ON_ERROR_STOP=1"
node help/tools/render-clips.mjs --list --out ../help-clips        # missing / stale / unchanged / draft
node help/tools/render-clips.mjs --only beleg-ablegen --out ../help-clips --force
```

The output directory `../help-clips` is the committed set: after rendering, run `sha256sum *.mp4 *.vtt *.json > SHA256SUMS` in it and `npm run check:help`. Every new rendering adds about the clip's size to the git history for good, so render only clips that are stale and commit them with the page change. Only clips whose hash changed (script, renderer version, uploaded files, `sources`, its own seed files and the members seed) are rendered again; the files of the others are not touched. `--check` fails if a clip is stale or missing. The picture is 1280 x 720, but it zooms smoothly to the part of the page a step is about, so that field labels are readable on a phone (see the ADR). Output: H.264 in MP4 (plays in Safari on iPhone, Chrome and Firefox), no audio, subtitles in a separate WebVTT file. No narration yet. `node --test` (in `frontend/`) tests hash and subtitle generation.

## Online application

The public form at `/antrag` is closed by default, and the app does not link it before login: it is reached from the club's website only. At go-live the Präsidium ticks "Online-Antrag offen" in the settings (or the operator sets `Club__Application__OnlineOpen=true`); a saved setting wins over the environment. The app refuses to open it in the settings until the privacy information is published and the record of processing with the entry about admission is approved; the environment variable is not checked, but the settings page shows what is missing. While it is closed, `/antrag` shows a hint with the link to the imprint, new online submissions are refused by the API, and confirmation links, guardian confirmations and paper applications keep working. The development configuration opens it.

## Documentation
- `docs/use-cases/` – use cases with acceptance criteria
- `docs/adr/` – architecture decisions

## License
MIT, see [LICENSE](LICENSE).
