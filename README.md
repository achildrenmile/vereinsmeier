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
| `Club:SettingsCacheSeconds` | 30 | Cache for the settings stored in the app |
| `Club:Takeover:RetentionDays` | 90 | Staged data from old member lists is deleted this many days after the last import (ADR 0010) |
| `Club:Takeover:WarningDays` | 14 | The app warns this many days before that deletion |
| `Club:Takeover:CompletionDays` | 14 | Validity of the personal link for completing the own data |
| `Club:Takeover:StatutesText`, `StatutesTextVersion` | see `TakeoverModel.cs` | Declaration on that link; change the version with the text |
| `Club:Offices:Functions` | Präsident, Vizepräsident, Schriftführer, Kassier | Functions of the Präsidium with `Name`, `Seats` and the suggested login `Role`; editable in the app (ADR 0012) |
| `Club:Offices:TermYears`, `AssemblyYears`, `ReminderDays` | 5, 5, 120 | Length of a term, years between general assemblies (at most 5), days a reminder comes before |
| `Club:Offices:ReportDetailMonths` | 6 | Months after which place of birth and address of a report that is still open are deleted (1 to 24) |
| `Club:Offices:ResignationNeedsSuccessor` | `true` | A resignation takes effect only with a successor |
| `Club:Offices:RegisterNumber` | – | Number in the register of associations (ZVR-Zahl) for reports |
| `Club:TimeZone` | `Europe/Vienna` | Time zone (IANA name) for "today", deadlines and daily jobs, independent of the server; read at start |

## Documentation
- `docs/use-cases/` – use cases with acceptance criteria
- `docs/adr/` – architecture decisions

## License
MIT, see [LICENSE](LICENSE).
