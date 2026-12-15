# REST API v1, OpenAPI & Health Probes

Miningcore exposes a versioned HTTP Minimal API (`/api/v1`, source-generated `System.Text.Json`), native OpenAPI 3.x documentation (`/openapi/v1.json`), container health probes (`/health/live`, `/health/ready`), and Prometheus metrics (`/metrics`) at `http://127.0.0.1:4000` by default (configurable under `api` in `config.json`).

> **Design Conventions:**
>
> - **All monetary values are 64-bit integer satoshis** (`*Sats`, `int64`) — zero floating-point rounding.
> - **Anonymous address-based identity:** Payout `address` is the primary identity; individual machines under an address are tracked as `workers`.
> - **Pagination:** 0-indexed (`page >= 0`), `pageSize` clamped to `[1, 100]` (default `20`), wrapped in `{ items, page, pageSize, totalItems, totalPages, hasMore }`.
> - **Errors:** Machine-readable RFC 9457 `ProblemDetails` (`application/problem+json`).
> - **Rate Limiting:** Per-IP fixed window (`api.rateLimiting`, default `120` req / `60s`, returning `429 Too Many Requests`). `/health/*` and `/metrics` are exempt.
> - **JSON Serialization:** `camelCase`, `null` properties omitted (`WhenWritingNull`).

## Infrastructure & Container Probes

- `GET /health/live` — **Liveness probe.** Lightweight process check (`"self"`); never queries PostgreSQL or `bitcoind` so transient downstream outages do not trigger container restart loops.
- `GET /health/ready` — **Readiness probe.** Checks PostgreSQL connectivity (`SELECT 1` within 2s) and confirms the pool has received an initial block template from `bitcoind`. Returns `503 Service Unavailable` until ready.
- `GET /openapi/v1.json` — **OpenAPI specification** generated natively via `Microsoft.AspNetCore.OpenApi` (Native AOT compatible).
- `GET /metrics` — **Prometheus exposition** (`text/plain; version=0.0.4; charset=utf-8`), IP-whitelisted (`api.metricsIpWhitelist`, localhost by default).

---

## `/api/v1` Endpoints

### Pool
- `GET /api/v1/pool` (`?topLimit=15&windowHours=24`) — Network status, pool stats, active Stratum ports & VarDiff settings (TLS files/passwords omitted), payout scheme, `minimumPayoutSats`, `totalBlocks`, `totalPaidSats`, `currentEffort`, and `topAddresses`.
- `GET /api/v1/pool/hashrate` (`?range=Hour|Day|Month&interval=Hour|Day`) — Time-series pool and network hashrate/difficulty points.

### Blocks & Payouts
- `GET /api/v1/blocks` (`?page=0&pageSize=20&state=confirmed|pending|orphaned`) — Paged `BlockSummary` items (`blockHeight`, `hash`, `status`, `networkDifficulty`, `confirmationProgress`, `effort`, `rewardSats`, `transactionId`, `minerAddress`, `source`, `created`).
- `GET /api/v1/payouts` (`?page=0&pageSize=20`) — Paged `PayoutSummary` items (`address`, `amountSats`, `transactionId`, `created`).

### Addresses & Workers
- `GET /api/v1/addresses` (`?page=0&pageSize=20&windowHours=24`) — Active payout addresses ordered by hashrate.
- `GET /api/v1/addresses/{address}` (`?window=Hour|Day|Month`) — Address overview: `pendingShares`, `pendingBalanceSats`, `totalPaidSats`, `todayPaidSats`, `lastPayout`, active `workers`, and `hashrateSamples`. Returns `404 ProblemDetails` if no activity exists.
- `GET /api/v1/addresses/{address}/hashrate` (`?window=Hour|Day|Month`) — Worker hashrate time-series snapshots.
- `GET /api/v1/addresses/{address}/payouts` (`?page=0&pageSize=20`) — Paged payout history for `{address}`.
- `GET /api/v1/addresses/{address}/earnings` (`?page=0&pageSize=30`) — Paged daily earnings totals (`date`, `amountSats`).
- `GET /api/v1/addresses/{address}/ledger` (`?page=0&pageSize=20`) — Paged balance change ledger (`address`, `amountSats`, `usage`, `created`).
- `GET /api/v1/addresses/{address}/settings` — Custom payout threshold (`{ "paymentThresholdSats": 500000 }`) or `404 ProblemDetails`.
- `PUT /api/v1/addresses/{address}/settings` — Update custom payout threshold (`{ "ipAddress": "203.0.113.10", "paymentThresholdSats": 500000 }`) verified against a recent mining IP (clamped to pool `minimumPayment`).

### Admin (IP-Whitelisted, Localhost Only by Default)
- `PUT /api/v1/admin/addresses/{address}/settings` — Update `{ "paymentThresholdSats": 500000 }` without miner IP verification (`api.adminIpWhitelist`).
