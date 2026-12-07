# vereinsmeier

Web-based club management for Austrian associations (Vereine nach VerG 2002): members, fees and dunning, cash book, receipts, Präsidium resolutions and general assembly, inventory.

Status: **early development**, not ready for real data.

## Features (MVP, in progress)
- **Members**: ordinary and supporting members, families, application → admission by resolution, fee categories with exemptions and proof expiry, exit and termination suggestions, self-service, GDPR export and deletion.
- **Fees and dunning**: yearly fee run with PDF notice and EPC QR code ("Zahlschein-QR"), bank statement import (CAMT.053, CSV), automatic matching, configurable reminder levels.
- **Cash book**: bank and cash accounts, income/expense statement, four-eyes approval, year-end export for auditors.
- **Receipts**: send a photo to a receipt mailbox; the tool stores it, detects duplicates, suggests date, amount, supplier and matching bank line; a human confirms.
- **Resolutions and GA**: meetings with quorum check, resolution register, GA invitation with notice period, motions, minutes.
- **Inventory**: items, locations, loans to members, maintenance log, QR labels.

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

## Documentation
- `docs/use-cases/` – use cases with acceptance criteria
- `docs/adr/` – architecture decisions

## License
MIT, see [LICENSE](LICENSE).
