# AGENTS.md

Operational instructions for AI coding agents working in `veritomo/miningcore`. Full contributor and governance policy lives in [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Commands

- Restore: `dotnet restore src`
- Build: `dotnet build --no-restore src`
- Test: `dotnet test --no-build src`
- Regenerate config schema (when `ClusterConfig` changes): `dotnet run --project src/Miningcore -- -gcs src/Miningcore/config.schema.json`

## Commit Convention

Use **Conventional Commits** strictly: `<type>(<optional-scope>): <imperative summary>` (`feat`, `fix`, `docs`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`).

## Guardrails

- **Always:**
  - Keep changes tightly scoped to the requested task; follow existing `.NET 6`, Autofac, Dapper, FluentValidation, and NLog patterns.
  - Preserve existing copyright headers, license files, and unrelated comments.
  - Report exact commands executed and actual results; never claim tests passed if `dotnet` was unavailable or skipped.
- **Ask First (before changing behavior or structure):**
  - Payout accounting, reward distribution, and wallet RPC transfers (`src/Miningcore/Payments/`)
  - Share validation, Stratum protocol, and coin consensus logic (`src/Miningcore/Stratum/`, `src/Miningcore/Mining/`, `src/Miningcore/Blockchain/`)
  - Native C/C++ hashing libraries (`src/Native/`)
  - PostgreSQL schema or migration scripts (`src/Miningcore/Persistence/Postgres/Scripts/`)
  - Adding NuGet packages or system dependencies
- **Never:**
  - Commit secrets, RPC credentials, wallet addresses, private keys, or live `config.json` files.
  - Hand-edit `src/Miningcore/config.schema.json` instead of regenerating it from `ClusterConfig`.
  - Introduce speculative abstractions, dead code, or sweeping unrelated refactors.
