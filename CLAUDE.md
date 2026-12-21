# vereinsmeier – notes for agents

- Public MIT repo. **Never commit real personal data, IBANs of real people, passwords or tokens.** Seed and test data are invented. Club-specific values (name, IBAN, fees) are configuration, not code.
- Language: code, comments, commits and docs in English; UI texts in German.
- Generic for Austrian associations: no club name in code, docs, commits or pull requests.
- Domain rules come from the use cases in `docs/use-cases/`. The tool **suggests** (termination, receipt assignment); a human or a resolution decides. Nothing is backdated.
- Every change to personal or financial data writes an audit entry (`Platform/Audit`).
- Build: `dotnet build` (warnings are errors), `cd frontend && npm run build`. Tests: see [AGENTS.md](AGENTS.md) (target tests locally, database tests in CI).
- Small, imperative commits.
- Dependencies must be MIT-compatible. PDFsharp/MigraDoc stays on 6.2.x (6.5 is AGPL-3.0-only).
