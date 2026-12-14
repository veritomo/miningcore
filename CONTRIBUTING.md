# Contributing to Miningcore

This repository (`veritomo/miningcore`) is an independently maintained Bitcoin-only fork of Miningcore led and governed solely by `@veritomo`.

> **Note for external contributors:** This project is maintained under a closed, maintainer-led governance model. External contributions are **not actively solicited**, and the maintainer retains sole discretion over scope, design, dependencies, and all merges.

---

## Contribution Policy

1. **Pre-approval required:** Do not open unsolicited pull requests, sweeping refactors, or speculative feature additions. Open an issue first to confirm whether a change aligns with the project before writing code.
2. **No unverified or automated spam:** Unsolicited, bulk, untested, or automated scanner PRs and issues will be closed immediately without review. Repeat offenders may be blocked.
3. **Verified and scoped submissions:** Anyone submitting an approved PR takes full responsibility for reviewing the diff, ensuring changes are tightly scoped, and running local build and test checks before requesting review.

---

## Commit Convention (Required)

All commits **must** follow [Conventional Commits](https://www.conventionalcommits.org/):

```text
<type>(<optional-scope>): <short imperative lowercase description>
```

**Allowed types:**

- `feat` — new feature or capability
- `fix` — bug fix
- `docs` — documentation (`README.md`, `CONTRIBUTING.md`, `SECURITY.md`, `AGENTS.md`, `docs/`)
- `refactor` — code change that neither fixes a bug nor adds a feature
- `perf` — performance improvement
- `test` — adding or fixing tests
- `build` — build scripts, `Dockerfile`, `.csproj`, or NuGet dependencies
- `ci` — `.github/workflows/`, Dependabot, or CI configuration
- `chore` — maintenance tasks, repo hygiene, or tooling

Append `!` after the type/scope (e.g. `feat(api)!: ...`) or include a `BREAKING CHANGE:` footer for breaking changes.

**Examples:**

```text
fix(payments): clamp miner threshold to pool minimum
feat(btc): support custom getblocktemplate rpc args
ci: target master branch in dotnet workflow
docs: update configuration guide and bitcoin protocol reference
```

---

## AI Coding Agent Guidelines

Day-to-day development uses AI coding agents (see [`AGENTS.md`](AGENTS.md) for the concise root entrypoint). When operating an agent on this codebase, follow these rules:

### Repository Map

| Path | Purpose |
| --- | --- |
| `src/Miningcore/` | Core `.NET 11` daemon, Stratum V1 server, Minimal API, PPLNS payouts, Bitcoin consensus logic |
| `src/Miningcore.Tests/` | xUnit test suite |
| `src/Miningcore/Persistence/Postgres/Scripts/` | PostgreSQL schema and migration scripts |
| `docs/` | Architecture, Bitcoin protocol reference, configuration, REST API, and `bitcoind` setup docs |
| `examples/` | Reference Bitcoin pool configuration |
| `Dockerfile` | Multi-stage Native AOT Linux container build |

### Build, Test & Native AOT Commands

```sh
dotnet restore src
dotnet build --no-restore src
dotnet test --no-build src
dotnet run --project src/Miningcore -- --dumpconfig -c examples/bitcoin_pool.json
dotnet publish src/Miningcore/Miningcore.csproj -c Release -r linux-x64 -o /tmp/aot-publish
```

> **Note:** Native AOT compilation on Linux requires `clang` and `zlib1g-dev`.

### Guardrails for Agents

- **Keep scope tight:** Touch only the files required for the requested change. Do not perform unrequested formatting sweeps or speculative refactors.
- **Match current architecture:** Follow `.NET 11` / `C# 15`, `Microsoft.Extensions.DependencyInjection`, `NpgsqlDataSource`, `Microsoft.Extensions.Logging` (`[LoggerMessage]`), Minimal APIs, and source-generated `System.Text.Json` patterns (`MiningcoreJsonContext`). Keep `src/Miningcore/Miningcore.csproj` zero-warning under `<PublishAot>true</PublishAot>`.
- **Stop and confirm on high-risk domains** before altering behavior:
  - Payout math, balances, and transaction construction (`src/Miningcore/Payments/`)
  - Share validation, difficulty/VarDiff accounting, Stratum protocol, and Bitcoin consensus logic (`src/Miningcore/Stratum/`, `src/Miningcore/Mining/`, `src/Miningcore/Blockchain/`) — preserve all invariants in [`docs/bitcoin-protocol.md`](docs/bitcoin-protocol.md)
  - PostgreSQL schema changes (`src/Miningcore/Persistence/Postgres/Scripts/`)
  - Adding new NuGet packages or external runtime dependencies
- **Verify honestly:** Report the exact commands run and never claim a build or test suite passed if the SDK/environment could not execute it.
- **Never commit secrets:** Keep real RPC credentials, wallet keys, certificates, and local `config.json` files out of git.

---

## Pull Request Checklist

- [ ] Pre-approved in an issue (for external contributors)
- [ ] Commits follow Conventional Commits format
- [ ] Changes are scoped, minimal, and reviewed end-to-end
- [ ] `dotnet build`, `dotnet test`, and Native AOT `dotnet publish` pass with zero `IL*` warnings
- [ ] Relevant docs or `examples/` updated if configuration, consensus, or API behavior changed

---

## Security

Do **not** open public issues or pull requests for security vulnerabilities. See [SECURITY.md](SECURITY.md) for private reporting via GitHub Security Advisories.
