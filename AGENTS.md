# vereinsmeier – notes for coding agents

Read [CLAUDE.md](CLAUDE.md) first: its rules (no real personal data, English code, generic for Austrian associations, audit entries, licences) apply to every agent.

## Tests while working

- Run only the tests of the code you change, by class or method:
  `dotnet test tests/Vereinsmeier.Tests --filter "FullyQualifiedName~ReceiptRuleTests"`
- Do not run the database tests locally. Every test class that needs a container (PostgreSQL, GreenMail) carries
  `[Trait("Category", "Integration")]` (`IntegrationTraitTests` enforces this). Agents have no Docker access and must not try to start containers.
- The widest local run is the suite without containers: `dotnet test --filter "Category!=Integration"`. Use it once before you open a pull request, not after every change.
- The full suite, including PostgreSQL, runs in CI on every pull request (`.github/workflows/ci.yml`, four shards). A pull request is ready when CI is green.
- Do not change or delete a test to make it pass. If a test looks wrong, say so in the pull request.
- Build warnings are errors: `dotnet build` must be clean.

## Pull requests

- One task per branch and pull request; small, imperative commits.
- The pull request lists what was tested locally (filter and result) and what is left to CI.
- Agents never merge.
