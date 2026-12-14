# Miningcore Architecture & Modernization Plan

> Status: **Active Baseline (Bitcoin-only, Linux-only, .NET 11 / C# 15)**

This document locks in the target architecture, storage/payout model, Native AOT migration roadmap, and performance verification strategy for the modernized `veritomo/miningcore` pool engine.

---

## 1. Locked Scope & Non-Goals

### In Scope
- **Platform:** Linux-only (`x86_64` / `arm64`), containerized deployment, built and published on `.NET 11` / `C# 15` with **Native AOT** (`PublishAot=true`) as the end-state binary target.
- **Blockchain:** **Bitcoin-only** (`SHA256d`, SegWit / Taproot coinbase outputs, BIP320 overt ASICBoost version rolling, Stratum V1 with an upgrade path to Stratum V2).
- **Payout Schemes:** **PPLNS** and **PPS+** only, backed by deterministic, auditable accounting.
- **Persistence:** **PostgreSQL 19** (leveraging declarative partitioning, `BRIN` indexes, binary `COPY`, `io_uring` async I/O, and pipelined/batched Npgsql access), with an explicit architectural decision on share storage below.
- **Observability:** Structured logging (`Microsoft.Extensions.Logging` source generation) and OpenTelemetry / Prometheus metrics (`System.Diagnostics.Metrics`).

### Explicitly Out of Scope (Non-Goals)
- Windows development or deployment, prebuilt native binaries (`libs/`), and C/C++ hashing libraries (`src/Native/`).
- Altcoins, Equihash/Zcash, Cryptonote, Ethereum/PoS, Ergo, masternode/founder/treasury reward splits, `coins.json` multi-coin plugin infrastructure.
- ZeroMQ multi-node `ShareRelay` / `ShareReceiver` / `BtStreamReceiver` clustering.
- `SOLO` and `PROP` payout schemes.
- Email (`MailKit`), Pushover, NiceHash auto-diff integration, runtime JSON schema generation, NSwag/Swagger, and legacy WebSocket push relays.
- Backwards compatibility with legacy Miningcore schemas, timestamps, or configuration fields.

---

## 2. Target System Architecture

```mermaid
flowchart LR
    Miners["ASIC Miners (Stratum TCP/TLS)"] -->|"Pipelines + Utf8Json"| Stratum["Stratum Ingress & Job Server"]
    Bitcoind["Bitcoin Core (JSON-RPC HTTP/2)"] -->|"getblocktemplate / submitblock"| Jobs["Block Template & Job Coordinator"]
    Jobs -->|"Lock-free Immutable Snapshot"| Stratum
    Stratum -->|"Bounded Channel&lt;Share&gt;"| Ingest["Share Ingestion & Ledger Worker"]
    Stratum -->|"Block Candidate"| Jobs
    Ingest -->|"Binary COPY / Partitioned Writes"| PG[("PostgreSQL 19")]
    Payout["Payout & Accounting Engine (PPLNS / PPS+)"] <-->|"Transactions & Balances"| PG
    Payout -->|"sendmany / PSBT RPC"| Bitcoind
    Api["Control & Stats API (Minimal APIs + /metrics)"] --> PG
    Api --> Stratum
```

### Core Subsystems

1. **Stratum Ingress & Job Server (`Stratum` + `Mining`)**
   - `Socket` accept loop feeding per-connection `System.IO.Pipelines` (`PipeReader` / `PipeWriter`) with zero `Stream` / `RecyclableMemoryStream` / `BufferBlock` wrappers.
   - Zero-allocation JSON-RPC framing using `Utf8JsonReader` and `Utf8JsonWriter` (replacing `Newtonsoft.Json` and `System.Reactive`).
   - Lock-free active job ring / immutable snapshot published via `Volatile.Read` / `Channel<T>` instead of `lock(jobLock)` + Rx `Subject`.
   - VarDiff and share-based banning evaluated inline on the worker context with `TimeProvider` (`System.TimeProvider`) instead of `IMasterClock`.

2. **Bitcoin Core Interface (`Blockchain.Bitcoin`)**
   - Direct `HttpClient` (HTTP/1.1 keep-alive or HTTP/2) with source-generated `System.Text.Json` DTOs for `getblocktemplate`, `submitblock`, `getblockchaininfo`, `gettransaction`, and `sendmany`.
   - Pure managed SHA-256d via `SHA256.HashData` (hardware SHA-NI / ARMv8 crypto extensions) and stack-allocated `Span<byte>` Merkle / coinbase serialization—eliminating `NBitcoin` and `BouncyCastle` once replaced.

3. **Share Ingestion Pipeline**
   - Stratum workers push lightweight value-type / pooled `ShareRecord` items into a bounded `System.Threading.Channels.Channel<ShareRecord>` (backpressure-aware, zero global `MessageBus` lock).
   - A dedicated batch writer flushes every *N* shares or *T* ms using `NpgsqlBinaryImporter` (`COPY ... FROM STDIN (FORMAT BINARY)`), falling back to a binary/NDJSON WAL file only on Postgres outage.

4. **Accounting & Payout Engine (`Payments`)**
   - `PeriodicTimer`-driven orchestrator using `NpgsqlDataSource` directly (no `Dapper`, no `AutoMapper`, no `Polly` v7 reflection).
   - Block maturity verification (`gettransaction` batching), reward accounting (`PPLNS` or `PPS+`), and atomic balance/payment ledger updates.

5. **Control, Stats & Metrics API (`Api`)**
   - ASP.NET Core **Minimal APIs** (`WebApplication.CreateSlimBuilder`) with source-generated JSON serialization (`JsonSerializerContext`), built-in `System.Threading.RateLimiting`, and `System.Diagnostics.Metrics` exposed for Prometheus/OTel scraping.

---

## 3. Share Storage & Payout Architecture (PPLNS + PPS+)

### Storage Decision: Partitioned PostgreSQL 19 vs. Append-Only Share Log

| Dimension | Option A: Declaratively Partitioned PostgreSQL 19 (Recommended First) | Option B: Append-Only Share Segment Log + PostgreSQL 19 Ledger |
|---|---|---|
| **Ingest Throughput** | Very high (`COPY BINARY` batches easily sustain 50k–200k+ shares/sec on NVMe) | Extreme (sequential `io_uring` / mmap append, 1M+ shares/sec) |
| **Retention / Cleanup** | Instant `DROP TABLE shares_YYYYMMDD` (zero vacuum/bloat) | Instant segment file unlink after checkpoint |
| **Operational Complexity** | Single stateful store, ACID snapshots across shares/blocks/balances | Two storage engines, custom crash recovery & compaction |
| **Query & Analytics** | Native SQL aggregation for stats/hashrate windows | Requires separate index or projection into Postgres |

**Decision:** Start with **Option A (Declaratively Partitioned PostgreSQL 19)** as the unified store behind a clean `IShareStore` abstraction (`AppendBatchAsync`, `ReadBackwardWindowAsync`, `PruneBeforeAsync`). Keep `ShareRecord` minimal and append-only so that if single-instance throughput ever saturates Postgres, Option B can be swapped behind `IShareStore` without touching Stratum or Payout logic.

#### PostgreSQL 19 Schema & Tuning Principles
- **Declarative Range Partitioning on `created`:** Daily or hourly partitions (`PARTITION BY RANGE (created)`). Dropping expired PPLNS windows becomes `DROP TABLE` instead of `DELETE FROM shares WHERE created < ...`, eliminating MVCC dead tuples and autovacuum storms.
- **`BRIN` Index on `created` + Narrow Composite Indexes:** Replace the 3 wide B-tree indexes on `shares` with a tiny `BRIN` index on `created` (and partition-local `(pool_id, created)` / `(miner_id, created)` only where queried).
- **Normalize High-Cardinality Strings:** Store integer/smallint `pool_id` and `miner_id` / `worker_id` lookup IDs rather than repeating full address strings, user-agents, and IP strings on every share row (cuts row size by ~60–75%).
- **Postgres 19 Features:** Enable `io_method = io_uring` on Linux containers, asynchronous I/O read/write batching, and `Npgsql` multiplexing (`NpgsqlDataSource`) with prepared binary `COPY` and pipelined batches.

### Unified PPLNS & PPS+ Accounting Model

Both schemes consume the same immutable share stream (`miner_id`, `share_difficulty`, `network_difficulty`, `created`, `block_height`):

1. **PPLNS (Pay Per Last N Shares)**
   - Triggered when a found block transitions from `Pending` → `Confirmed` (after coinbase maturity).
   - Streams shares backward from `block.created` using forward-only `NpgsqlDataReader` (no full `ToArray()` materialization, no AutoMapper, no second scan for discarded-share logging) until accumulated normalized score $\sum (\text{shareDiff} / \text{netDiff}) \ge W$ (configurable factor $W$, e.g., `2.0`).
   - Credits `(shareScore / W) * distributableBlockReward` into the transactional ledger (`balance_changes` + `balances`).
   - Advances the pool's pruning watermark so partitions older than the active window can be dropped cleanly.

2. **PPS+ (Pay Per Share Plus)**
   - **Base Subsidy (PPS):** Every accepted share immediately accrues expected base block subsidy value:
     $$\text{BaseCredit} = \frac{\text{shareDiff}}{\text{networkDiff}} \times \text{BlockSubsidy} \times (1 - \text{PoolFee})$$
     evaluated in exact integer **satoshis (`long`)** or high-precision `decimal` (accumulated in micro-satoshis / `decimal(28,12)` to prevent rounding drift).
   - **Transaction Fees (`+`):** Pool-captured transaction fees from blocks found over a configurable settlement window (e.g., rolling PPLNS-style or round window of recent blocks' `actualReward - blockSubsidy`) are distributed pro-rata by share difficulty across contributors in that window—keeping fee payout backed by actual realized block fees while base subsidy remains smooth and variance-free.
   - **Risk & Reserve Ledger:** Track pool PPS variance reserve explicitly in Postgres (`pool_reserves`) so operator exposure and fee margins are auditable in real time.

---

## 4. Native AOT & Dependency Elimination Roadmap

With `<IsAotCompatible>true</IsAotCompatible>` already enabled on `Miningcore.csproj`, the compiler currently flags trimming/AOT blockers (`IL2026`, `IL2070`, `IL3000`, `IL3050`). Note also that `AutoMapper 12.0.1` triggers `NU1903` vulnerability warnings and must be removed early.

Execute replacements in this dependency order:

| Phase | Remove | Replace With | AOT / Perf Payoff |
|---|---|---|---|
| **Phase 1: DI, Mapping & Config** | `Autofac`, `AutoMapper`, `FluentValidation`, `Newtonsoft.Json` (config/RPC), `McMaster` | `Microsoft.Extensions.DependencyInjection`, explicit static mappers, `System.Text.Json` `[JsonSerializable]` source-gen, manual validation, minimal args parser | Clears `NU1903` alerts, removes assembly scanning (`IL2026`), cuts startup & allocation overhead |
| **Phase 1B+: Bitcoin-Only De-Abstraction** *(Completed)* | `coins.json` / `CoinTemplate` / `CoinFamily`, `Extra` config bags, `HashAlgorithmFactory` / `IHashAlgorithm`, PoS/masternode/founder hooks, single-impl `JobManagerBase`/`PoolBase`/`PayoutHandlerBase`/`WorkerContextBase`/`ExtraNonceProviderBase`/`IBanManager` | Direct `BitcoinPool`, `BitcoinJobManager`, `BitcoinPayoutHandler`, `BitcoinWorkerContext`, `BitcoinExtraNonceProvider`, `IntegratedBanManager`, static `Sha256D` & `BitcoinConstants`, strongly typed `ClusterConfig` | Eliminates multi-coin config indirection, polymorphic hasher dispatch, and dead base-class hierarchies prior to Phase 2 |
| **Phase 2: Async Messaging & Logging** | `System.Reactive`, `TPL Dataflow` (`BufferBlock`), `MessageBus`, `NLog`, `Polly` v7 | `System.Threading.Channels`, `PeriodicTimer`, `TimeProvider`, `Microsoft.Extensions.Logging` (`[LoggerMessage]`), lightweight resilience helpers | Removes global `MessageBus` lock, Rx allocations, and reflection-heavy NLog layout parsing |
| **Phase 3: Persistence & API** | `Dapper`, `Microsoft.AspNetCore.Mvc`, `prometheus-net` (optional) | Raw `NpgsqlDataSource` + `NpgsqlBatch` + binary `COPY`, ASP.NET Core Minimal APIs (`CreateSlimBuilder`), `System.Diagnostics.Metrics` | Eliminates MVC (`IL2026`) and Dapper IL emit; enables full `PublishAot=true` |
| **Phase 4: Hot-Path Zero-Alloc & NBitcoin Removal** | `Microsoft.IO.RecyclableMemoryStream`, `NBitcoin`, `CircularBuffer` | `System.IO.Pipelines` + `Utf8JsonReader`/`Writer`, ~400 LOC pure managed `Span<byte>` Bitcoin coinbase/Bech32m/Base58Check/Merkle serializer | Zero-allocation Stratum hot path; zero third-party crypto/RPC dependencies |
| **Phase 5: Native AOT Gate** | — | `<PublishAot>true</PublishAot>` + `<InvariantGlobalization>true</InvariantGlobalization>` + distroless/chiseled Linux container | Single native Linux binary, instant cold start, minimal memory footprint |

---

## 5. Performance & Verification Strategy

1. **Test Harness (`src/Miningcore.Tests`)**
   - Unit tests for Bitcoin coinbase construction, Bech32/Bech32m/P2PKH/P2SH outputs, SHA256d share/block validation, VarDiff retargeting, and exact satoshi-level PPLNS + PPS+ accounting invariants (conservation of value, rounding bounds, orphan handling).
   - Containerized **PostgreSQL 19** integration tests (`docker-compose.yml`) validating partitioned `COPY`, PPLNS window queries, PPS+ micro-accrual ledger, and concurrent payout transactions.
2. **Microbenchmarks (`BenchmarkDotNet`)**
   - Dedicated non-skipped benchmark suite measuring:
     - Stratum JSON-RPC parse + validate + serialize round-trip (allocations/op & ns/op),
     - `Sha256D` + header serialization + share difficulty check,
     - Batch binary `COPY` ingestion rate and PPLNS window calculation throughput.
3. **CI / AOT Publish Gate**
   - `.github/workflows/dotnet.yml` runs `dotnet restore`, `dotnet build`, `dotnet test`, and (once Phase 3/4 completes) `dotnet publish -c Release -r linux-x64 -p:PublishAot=true` with zero trim/AOT warnings.
