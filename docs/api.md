# REST API & Metrics

Miningcore exposes an HTTP Minimal API (`System.Text.Json` source-generated) and Prometheus-compatible `/metrics` endpoint at `http://127.0.0.1:4000` by default (configurable under `api` in `config.json`).

> **Notes:**
>
> - `null` JSON properties are omitted (`DefaultIgnoreCondition = WhenWritingNull`) and property names use `camelCase`.
> - Fixed-window per-IP rate limiting is enabled by default (`120` requests per `60` seconds via `api.rateLimiting`, returning HTTP `429 Too Many Requests`).
> - Pagination query parameters `page` are **0-indexed** (`page=0` is the first page, `pageSize` defaults to `15`).
> - CORS is enabled (`AllowAnyOrigin`, `AllowAnyMethod`, `AllowAnyHeader`) along with response compression.

## Endpoints

### Cluster & Utility

- `GET /api/help` — Plain-text list of all mapped HTTP routes (via `EndpointDataSource`)
- `GET /api/health-check` — Health check (`👍`)
- `GET /api/blocks` — Paged blocks across all enabled pools

### Pools

- `GET /api/pools` — All enabled pools and live stats
- `GET /api/pools/<pool-id>` — Single pool configuration and stats
- `GET /api/pools/<pool-id>/performance` — Pool performance history
- `GET /api/pools/<pool-id>/miners` — Top miners by hashrate
- `GET /api/pools/<pool-id>/blocks` and `GET /api/v2/pools/<pool-id>/blocks` — Paged pool blocks
- `GET /api/pools/<pool-id>/payments` and `GET /api/v2/pools/<pool-id>/payments` — Paged pool payments

### Miners

- `GET /api/pools/<pool-id>/miners/<address>` — Miner summary, workers, and performance samples
- `GET /api/pools/<pool-id>/miners/<address>/payments` and `GET /api/v2/pools/<pool-id>/miners/<address>/payments` — Miner payment history
- `GET /api/pools/<pool-id>/miners/<address>/balancechanges` and `GET /api/v2/pools/<pool-id>/miners/<address>/balancechanges` — Miner balance change ledger
- `GET /api/pools/<pool-id>/miners/<address>/earnings/daily` and `GET /api/v2/pools/<pool-id>/miners/<address>/earnings/daily` — Daily miner earnings
- `GET /api/pools/<pool-id>/miners/<address>/performance` — Miner worker performance samples
- `GET /api/pools/<pool-id>/miners/<address>/settings` — Read miner payout settings
- `POST /api/pools/<pool-id>/miners/<address>/settings` — Update miner payout threshold

### Admin (IP-Whitelisted, Localhost Only by Default)

- `GET /api/admin/stats/gc`
- `POST /api/admin/forcegc`
- `GET /api/admin/pools/<pool-id>/miners/<address>/getbalance`
- `GET /api/admin/pools/<pool-id>/miners/<address>/settings`
- `POST /api/admin/pools/<pool-id>/miners/<address>/settings`

### Metrics (IP-Whitelisted, Localhost Only by Default)

- `GET /metrics` — Prometheus text exposition (`text/plain; version=0.0.4; charset=utf-8`) backed by `System.Diagnostics.Metrics` (`Meter` `"Miningcore"`)

---

## Cluster & Utility

### `GET /api/help`

Returns a newline-delimited list of active `/api` routes and HTTP methods.

### `GET /api/health-check`

Returns `200 OK` with `👍`.

### `GET /api/blocks`

Returns paged blocks across all enabled pools.

**Query Parameters:**

- `page` (int, default `0`) — 0-based page index
- `pageSize` (int, default `15`)
- `state` (repeatable enum: `confirmed`, `pending`, `orphaned`; defaults to all three)

---

## Pools

### `GET /api/pools`

Returns summary configuration and current stats for all enabled pools.

**Query Parameters:**

- `topMinersRange` (uint, default `24`) — Lookback window in hours for `topMiners`

**Example Response:**

```json
{
  "pools": [
    {
      "id": "btc-1",
      "coin": {
        "type": "BTC",
        "name": "Bitcoin",
        "symbol": "BTC",
        "algorithm": "SHA256D"
      },
      "ports": {
        "3333": {
          "listenAddress": "0.0.0.0",
          "name": "ASIC Mining",
          "difficulty": 1024.0,
          "varDiff": {
            "minDiff": 512.0,
            "targetTime": 15.0,
            "retargetTime": 90.0,
            "variancePercent": 30.0
          }
        }
      },
      "paymentProcessing": {
        "enabled": true,
        "minimumPayment": 0.001,
        "payoutScheme": "PPLNS",
        "payoutSchemeConfig": {
          "factor": 2.0
        }
      },
      "shareBasedBanning": {
        "enabled": true,
        "checkThreshold": 50,
        "invalidPercent": 50.0,
        "time": 600
      },
      "clientConnectionTimeout": 600,
      "jobRebroadcastTimeout": 10,
      "blockRefreshInterval": 500,
      "poolFeePercent": 1.0,
      "address": "bc1q...",
      "addressInfoLink": "https://www.blockchain.com/btc/address/bc1q...",
      "poolStats": {
        "connectedMiners": 12,
        "poolHashrate": 450000000000000.0,
        "sharesPerSecond": 4.2
      },
      "networkStats": {
        "networkType": "Main",
        "networkHashrate": 750000000000000000000.0,
        "networkDifficulty": 100000000000000.0,
        "lastNetworkBlockTime": "2026-12-14T10:35:55Z",
        "blockHeight": 900000,
        "connectedPeers": 16
      },
      "topMiners": [
        {
          "miner": "bc1q...",
          "hashrate": 125000000000000.0,
          "sharesPerSecond": 1.2
        }
      ],
      "totalPaid": 12.5,
      "totalBlocks": 18,
      "lastPoolBlockTime": "2026-12-14T09:12:00Z",
      "poolEffort": 0.82
    }
  ]
}
```

> **Note:** Sensitive fields (`ports.*.tlsPfxFile`, `ports.*.tlsPfxPassword`, and `paymentProcessing.walletPassword`) are automatically stripped from API responses.

### `GET /api/pools/<pool-id>`

Returns `{ "pool": { ... } }` with the same `PoolInfo` structure for a single pool. Accepts `?topMinersRange=24`.

### `GET /api/pools/<pool-id>/performance`

Returns aggregated pool and network stats samples.

**Query Parameters:**

- `r` — Range: `Day` (default, last 24 hours) or `Month` (last 30 days)
- `i` — Interval: `Hour` (default) or `Day`

**Example Response:**

```json
{
  "stats": [
    {
      "poolHashrate": 450000000000000.0,
      "connectedMiners": 12,
      "validSharesPerSecond": 4,
      "networkHashrate": 750000000000000000000.0,
      "networkDifficulty": 100000000000000.0,
      "created": "2026-12-14T10:00:00Z"
    }
  ]
}
```

### `GET /api/pools/<pool-id>/miners`

Returns top miners by hashrate.

**Query Parameters:**

- `page` (int, default `0`)
- `pageSize` (int, default `15`)
- `topMinersRange` (uint, default `24`) — Lookback window in hours

### `GET /api/pools/<pool-id>/blocks` and `/api/v2/pools/<pool-id>/blocks`

Returns blocks found by the pool.

**Query Parameters:**

- `page` (int, default `0`)
- `pageSize` (int, default `15`)
- `state` (repeatable: `confirmed`, `pending`, `orphaned`)

**V1 Response (`Block[]`):**

```json
[
  {
    "poolId": "btc-1",
    "blockHeight": 900000,
    "networkDifficulty": 100000000000000.0,
    "status": "confirmed",
    "type": "block",
    "confirmationProgress": 1.0,
    "effort": 0.85,
    "transactionConfirmationData": "bb0b42b4936cfa210da7308938ad6d2d34c5339d45b61c750c1e0be2475ec039",
    "reward": 3.125,
    "infoLink": "https://www.blockchain.com/btc/block/00000000...",
    "hash": "00000000...",
    "miner": "bc1q...",
    "source": "eu1",
    "created": "2026-12-14T07:41:39.664172Z"
  }
]
```

**V2 Response (`PagedResultResponse<Block[]>`):**

```json
{
  "result": [],
  "pageCount": 4,
  "success": true
}
```

### `GET /api/pools/<pool-id>/payments` and `/api/v2/pools/<pool-id>/payments`

Returns payments issued by the pool. Accepts `page` (default `0`) and `pageSize` (default `15`). V2 wraps the array in `{ "result": [...], "pageCount": <uint>, "success": true }`.

---

## Miners

### `GET /api/pools/<pool-id>/miners/<address>`

Returns current miner stats and worker performance samples directly (no outer wrapper object).

**Query Parameters:**

- `perfMode` — `Hour` (3-minute samples), `Day` (default, hourly samples), or `Month` (daily samples)

**Example Response:**

```json
{
  "pendingShares": 16000,
  "pendingBalance": 0.0123,
  "totalPaid": 0.105,
  "todayPaid": 0.005,
  "lastPayment": "2026-12-14T06:00:00Z",
  "lastPaymentLink": "https://www.blockchain.com/btc/tx/...",
  "performance": {
    "created": "2026-12-14T10:07:23Z",
    "workers": {
      "asic1": {
        "hashrate": 100000000000000.0,
        "sharesPerSecond": 0.5
      }
    }
  },
  "performanceSamples": [
    {
      "created": "2026-12-14T10:00:00Z",
      "workers": {
        "asic1": {
          "hashrate": 100000000000000.0,
          "sharesPerSecond": 0.5
        }
      }
    }
  ]
}
```

> **Note:** `workers` is a dictionary keyed by worker name (or `""` for the unnamed default worker). Sum all entries to get total miner hashrate.

### `GET /api/pools/<pool-id>/miners/<address>/payments` and `/api/v2/.../payments`

Returns payments sent to the miner (`page`, `pageSize`).

### `GET /api/pools/<pool-id>/miners/<address>/balancechanges` and `/api/v2/.../balancechanges`

Returns balance change records (`poolId`, `address`, `amount`, `usage`, `created`). Accepts `page` and `pageSize`.

### `GET /api/pools/<pool-id>/miners/<address>/earnings/daily` and `/api/v2/.../earnings/daily`

Returns daily earnings entries (`amount`, `date`). Accepts `page` and `pageSize`.

### `GET /api/pools/<pool-id>/miners/<address>/performance`

Returns `WorkerPerformanceStatsContainer[]` for the miner.

**Query Parameters:**

- `mode` — `Hour`, `Day` (default), or `Month`

### `GET /api/pools/<pool-id>/miners/<address>/settings`

Returns `{ "paymentThreshold": <decimal> }` (or `404` if the miner has no custom settings stored).

### `POST /api/pools/<pool-id>/miners/<address>/settings`

Allows a miner to update their minimum payout threshold by proving ownership with an IP address that recently submitted shares for that wallet. Clamped to at least the pool's `paymentProcessing.minimumPayment`.

**Request Body:**

```json
{
  "ipAddress": "203.0.113.10",
  "settings": {
    "paymentThreshold": 0.005
  }
}
```

---

## Admin API

All `/api/admin/*` routes are protected by `IPAccessWhitelistMiddleware` (`api.adminIpWhitelist`, defaulting to localhost only).

- `GET /api/admin/stats/gc` — Returns `.NET` GC counts (`gcGen0`, `gcGen1`, `gcGen2`) and `memAllocated`.
- `POST /api/admin/forcegc` — Triggers a full Gen 2 garbage collection (`Ok`).
- `GET /api/admin/pools/<pool-id>/miners/<address>/getbalance` — Returns the current database balance (`decimal`).
- `GET /api/admin/pools/<pool-id>/miners/<address>/settings` — Reads miner settings without IP verification.
- `POST /api/admin/pools/<pool-id>/miners/<address>/settings` — Updates miner settings (`{ "paymentThreshold": 0.005 }`) without miner IP verification.

---

## Prometheus Metrics (`/metrics`)

Miningcore emits metrics via `System.Diagnostics.Metrics` (`Meter` name: `"Miningcore"`) and serves Prometheus text exposition (`GET /metrics`), restricted by `api.metricsIpWhitelist` (localhost only by default):

- `miningcore_pool_connections` (gauge, label `pool`)
- `miningcore_pool_hashrate` (gauge, label `pool`)
- `miningcore_shares_total` / `miningcore_valid_shares_total` / `miningcore_invalid_shares_total` (counters, label `pool`)
- `miningcore_rpcrequest_execution_time` (`_sum` / `_count`, labels `pool`, `method`)
- `miningcore_stratum_request_execution_time` (`_sum` / `_count`, labels `pool`, `method`)
- `miningcore_api_request_execution_time` (`_sum` / `_count`, label `request`)
