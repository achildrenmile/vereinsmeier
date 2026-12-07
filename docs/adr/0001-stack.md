# ADR 0001: Stack and structure

Status: accepted (2026-12-07)

- .NET 10, ASP.NET Core minimal APIs, EF Core with PostgreSQL (Npgsql), snake_case naming.
- One project `Vereinsmeier.Api` with one folder per module (Members, Fees, Cash, Receipts, Governance, Inventory) plus `Platform` (audit, mail, jobs, settings). A club has tens to hundreds of members; a modular monolith in one assembly is enough.
- API and worker are the same image; `VM_ROLE=api` serves HTTP, `VM_ROLE=worker` runs background jobs (mail, IMAP poll, dunning).
- Frontend: React + Vite + TypeScript, served by nginx as a separate image.
- Schema changes: EF Core migrations, applied by the worker at start (single replica).
