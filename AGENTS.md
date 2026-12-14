# AGENTS.md

Operational instructions for AI coding agents working in `veritomo/miningcore`. Full contributor and governance policy lives in [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Commands

- Restore: `dotnet restore src`
- Build: `dotnet build --no-restore src`
- Test: `dotnet test --no-build src`
- Config smoke check: `dotnet run --project src/Miningcore -- --dumpconfig -c examples/bitcoin_pool.json`

## Commit Convention

Use **Conventional Commits** strictly: `<type>(<optional-scope>): <imperative summary>` (`feat`, `fix`, `docs`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`).

## Bitcoin Consensus & BIP References

Authoritative specification lives in [`docs/bitcoin-protocol.md`](docs/bitcoin-protocol.md). Preserve all consensus invariants when modifying Bitcoin/Stratum code:

- **BIP16 / P2PKH / P2SH (`scriptPubKey`):** Base58Check address decoding (`1...`, `3...`, testnet/regtest equivalents) with double-SHA256 checksum and network prefix verification.
- **BIP22 / BIP23 (`getblocktemplate`):** Mandatory `'!'-prefixed` rule enforcement, witness transactions, `default_witness_commitment`, `mintime`/`curtime` timestamp bounds, target/`bits` hex validation, `submitblock`, and `preciousblock`.
- **BIP34 / BIP54 (`coinbase`):** Minimally encoded block height push + `coinbaseaux.flags` + explicit `0x08` extranonce push in coinbase `scriptSig`; `scriptSig` length strictly within `[2, 100]` bytes; BIP54 `nSequence = 0xfffffffe` and `nLockTime = height - 1`; startup `decoderawtransaction` verification.
- **BIP141 (SegWit Block Serialization):** Non-witness coinbase `txid` for Merkle root vs. witness coinbase (`0x00 0x01` marker/flag + 32 zero-byte witness reserved stack item) for `submitblock` when `default_witness_commitment` is present.
- **BIP173 / BIP341 / BIP350 (Bech32 & Bech32m):** Witness v0 (`const = 1`) and Taproot v1–v16 (`const = 0x2bc830a3`) decoding, case-mixing rejection, and padding verification.
- **BIP320 (Overt ASICBoost):** Version-rolling mask (`0x1fffe000`) validation and inclusion of `versionBits` in Stratum duplicate-share keys.
- **Work Uniqueness:** Unique 32-bit `ExtraNonce1` partitioning (`[4-bit instanceId | 28-bit monotonic counter]`) + fixed-length `ExtraNonce2` (`4` bytes / `8` hex chars) so ASICs never collide.

## Guardrails

- **Always:**
  - Keep changes tightly scoped to the requested task; follow `.NET 11` / `C# 15`, `Microsoft.Extensions.DependencyInjection`, `NpgsqlDataSource`, `Microsoft.Extensions.Logging` (`[LoggerMessage]`), and source-generated `System.Text.Json` patterns.
  - Preserve existing copyright headers, license files, and unrelated comments.
  - Report exact commands executed and actual results; never claim tests passed if `dotnet` was unavailable or skipped.
- **Ask First (before changing behavior or structure):**
  - Payout accounting, reward distribution, and wallet RPC transfers (`src/Miningcore/Payments/`)
  - Share validation, Stratum protocol, and coin consensus logic (`src/Miningcore/Stratum/`, `src/Miningcore/Mining/`, `src/Miningcore/Blockchain/`)
  - PostgreSQL schema or migration scripts (`src/Miningcore/Persistence/Postgres/Scripts/`)
  - Adding NuGet packages or system dependencies
- **Never:**
  - Commit secrets, RPC credentials, wallet addresses, private keys, or live `config.json` files.
  - Introduce speculative abstractions, dead code, or sweeping unrelated refactors.
