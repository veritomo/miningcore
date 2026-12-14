# Contributing to Miningcore

This repository (`veritomo/miningcore`) is an independently maintained fork of Miningcore led and governed solely by `@veritomo`.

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

- `feat` — new feature or coin/pool capability
- `fix` — bug fix
- `docs` — documentation (`README.md`, `CONTRIBUTING.md`, `SECURITY.md`, `docs/`)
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
docs: add security policy and agent guardrails
```

---

## AI Coding Agent Guidelines

Much of this project's day-to-day development uses AI coding agents (see [`AGENTS.md`](AGENTS.md) for the concise root entrypoint). When operating an agent on this codebase, follow these rules:

### Repository Map

| Path | Purpose |
| --- | --- |
| `src/Miningcore/` | Core .NET 6 daemon, Stratum servers, API, payouts, blockchain adapters |
| `src/Miningcore.Tests/` | xUnit test suite |
| `src/Native/` | Native C/C++ hashing libraries (`libcryptonight`, `libethhash`, `libkawpow`, `libmultihash`, etc.) |
| `src/Miningcore/Persistence/Postgres/Scripts/` | PostgreSQL schema and migration scripts |
| `src/Miningcore/coins.json` | Coin templates (must align with `ClusterConfig` models) |
| `src/Miningcore/config.schema.json` | JSON Schema generated from `ClusterConfig` |
| `docs/` | Configuration, REST API, and daemon setup documentation |
| `examples/` | Reference pool configurations |

### Build, Test & Schema Commands

```sh
dotnet restore src
dotnet build --no-restore src
dotnet test --logger:"console;verbosity=detailed" --no-build --verbosity normal src
```

If you modify configuration classes in [`ClusterConfig.cs`](src/Miningcore/Configuration/ClusterConfig.cs), regenerate [`config.schema.json`](src/Miningcore/config.schema.json) rather than hand-editing it:

```sh
dotnet run --project src/Miningcore -- -gcs src/Miningcore/config.schema.json
```

> **Note:** Building native C/C++ libraries on Linux requires `cmake`, `build-essential`, `libssl-dev`, `pkg-config`, `libboost-all-dev`, `libsodium-dev`, and `libzmq5`.

### Guardrails for Agents

- **Keep scope tight:** Touch only the files required for the requested change. Do not perform unrequested formatting sweeps or speculative refactors.
- **Match existing patterns:** Follow existing `.NET 6`, Autofac DI, Dapper/Postgres, FluentValidation, and NLog conventions.
- **Stop and confirm on high-risk domains** before altering behavior:
  - Payout math, balances, and transaction construction (`src/Miningcore/Payments/`)
  - Share validation, difficulty/VarDiff accounting, and Stratum protocol handlers (`src/Miningcore/Stratum/`, `src/Miningcore/Mining/`, `src/Miningcore/Blockchain/`)
  - Native C/C++ hashing code (`src/Native/`)
  - PostgreSQL schema changes (`src/Miningcore/Persistence/Postgres/Scripts/`)
  - Adding new NuGet packages or external runtime dependencies
- **Verify honestly:** Report the exact commands run and never claim a build or test suite passed if the SDK/environment could not execute it.
- **Never commit secrets:** Keep real RPC credentials, wallet keys, certificates, and local `config.json` files out of git.

---

## Pull Request Checklist

- [ ] Pre-approved in an issue (for external contributors)
- [ ] Commits follow Conventional Commits format
- [ ] Changes are scoped, minimal, and reviewed end-to-end
- [ ] `dotnet build` and `dotnet test` pass (or note explicitly if native/DB constraints prevented running a subset)
- [ ] Relevant docs, `config.schema.json`, or `examples/` updated if configuration or API behavior changed

---

## Security

Do **not** open public issues or pull requests for security vulnerabilities. See [SECURITY.md](SECURITY.md) for private reporting via GitHub Security Advisories.
