# REST API & Metrics

Miningcore exposes an HTTP Minimal API (`System.Text.Json` source-generated) and Prometheus-compatible `/metrics` endpoint at `http://127.0.0.1:4000` by default (configurable under `api` in `config.json`).

> **Notes:**
>
> - `null` JSON properties are omitted (`DefaultIgnoreCondition = WhenWritingNull`) and property names use `camelCase`.
> - Fixed-window per-IP rate limiting is enabled by default (`120` requests per `60` seconds via `api.rateLimiting`, returning HTTP `429 Too Many Requests`).
> - Pagination query parameters `page` are **0-indexed** (`page=0` is the first page, `pageSize` defaults to `15`).
> - CORS is enabled (`AllowAnyOrigin`, `AllowAnyMethod`, `AllowAnyHeader`) along with response compression.

## Endpoints

### Utility

- `GET /api/help` — Plain-text list of all mapped HTTP routes (via `EndpointDataSource`)
- `GET /api/health-check` — Health check (`👍`)

### Pool

- `GET /api/pool` — Pool configuration and live stats
- `GET /api/pool/performance` — Pool performance history
- `GET /api/miners` — Top miners by hashrate
- `GET /api/blocks` and `GET /api/v2/blocks` — Paged pool blocks
- `GET /api/payments` and `GET /api/v2/payments` — Paged pool payments

### Miners

- `GET /api/miners/<address>` — Miner summary, workers, and performance samples
- `GET /api/miners/<address>/payments` and `GET /api/v2/miners/<address>/payments` — Miner payment history
- `GET /api/miners/<address>/balancechanges` and `GET /api/v2/miners/<address>/balancechanges` — Miner balance change ledger
- `GET /api/miners/<address>/earnings/daily` and `GET /api/v2/miners/<address>/earnings/daily` — Daily miner earnings
- `GET /api/miners/<address>/performance` — Miner worker performance samples
- `GET /api/miners/<address>/settings` — Read miner payout settings
- `POST /api/miners/<address>/settings` — Update miner payout threshold

### Admin (IP-Whitelisted, Localhost Only by Default)

- `GET /api/admin/stats/gc`
- `POST /api/admin/forcegc`
- `GET /api/admin/miners/<address>/getbalance`
- `GET /api/admin/miners/<address>/settings`
- `POST /api/admin/miners/<address>/settings`

### Metrics (IP-Whitelisted, Localhost Only by Default)

- `GET /metrics` — Prometheus text exposition (`text/plain; version=0.0.4; charset=utf-8`) backed by `System.Diagnostics.Metrics` (`Meter` `"Miningcore"`)

---

## Utility

### `GET /api/help`

Returns a newline-delimited list of active `/api` routes and HTTP methods.

### `GET /api/health-check`

Returns `200 OK` with `👍`.

---

## Pool

### `GET /api/pool`

Returns summary configuration and current stats for the pool.

**Query Parameters:**

- `topMinersRange` (uint, default `24`) — Lookback window in hours for `topMiners`

**Example Response:**

```json
{
  "pool": {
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
      "minimumPayment": 100000,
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
    "totalPaid": 1250000000,
    "totalBlocks": 18,
    "lastPoolBlockTime": "2026-12-14T09:12:00Z",
    "poolEffort": 0.82
  }
}
```

> **Note:** Sensitive fields (`ports.*.tlsPfxFile`, `ports.*.tlsPfxPassword`, and `paymentProcessing.walletPassword`) are automatically stripped from API responses.

### `GET /api/pool/performance`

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

### `GET /api/miners`

Returns top miners by hashrate.

**Query Parameters:**

- `page` (int, default `0`)
- `pageSize` (int, default `15`)
- `topMinersRange` (uint, default `24`) — Lookback window in hours

### `GET /api/blocks` and `GET /api/v2/blocks`

Returns blocks found by the pool.

**Query Parameters:**

- `page` (int, default `0`)
- `pageSize` (int, default `15`)
- `state` (repeatable: `confirmed`, `pending`, `orphaned`)

**V1 Response (`Block[]`):**

```json
[
  {
    "blockHeight": 900000,
    "networkDifficulty": 100000000000000.0,
    "status": "confirmed",
    "type": "block",
    "confirmationProgress": 1.0,
    "effort": 0.85,
    "transactionConfirmationData": "bb0b42b4936cfa210da7308938ad6d2d34c5339d45b61c750c1e0be2475ec039",
    "reward": 312500000,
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

### `GET /api/payments` and `GET /api/v2/payments`

Returns payments issued by the pool. Accepts `page` (default `0`) and `pageSize` (default `15`). V2 wraps the array in `{ "result": [...], "pageCount": <uint>, "success": true }`.

---

## Miners

### `GET /api/miners/<address>`

Returns current miner stats and worker performance samples directly (no outer wrapper object).

**Query Parameters:**

- `perfMode` — `Hour` (3-minute samples), `Day` (default, hourly samples), or `Month` (daily samples)

**Example Response:**

```json
{
  "pendingShares": 16000,
  "pendingBalance": 1230000,
  "totalPaid": 10500000,
  "todayPaid": 500000,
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

### `GET /api/miners/<address>/payments` and `GET /api/v2/miners/<address>/payments`

Returns payments sent to the miner (`page`, `pageSize`).

### `GET /api/miners/<address>/balancechanges` and `GET /api/v2/miners/<address>/balancechanges`

Returns balance change records (`address`, `amount`, `usage`, `created`). Accepts `page` and `pageSize`.

### `GET /api/miners/<address>/earnings/daily` and `GET /api/v2/miners/<address>/earnings/daily`

Returns daily earnings entries (`amount`, `date`). Accepts `page` and `pageSize`.

### `GET /api/miners/<address>/performance`

Returns `WorkerPerformanceStatsContainer[]` for the miner.

**Query Parameters:**

- `mode` — `Hour`, `Day` (default), or `Month`

### `GET /api/miners/<address>/settings`

Returns `{ "paymentThreshold": <int64> }` (in satoshis, or `404` if the miner has no custom settings stored).

### `POST /api/miners/<address>/settings`

Allows a miner to update their minimum payout threshold by proving ownership with an IP address that recently submitted shares for that wallet. Clamped to at least the pool's `paymentProcessing.minimumPayment`.

**Request Body:**

```json
{
  "ipAddress": "203.0.113.10",
  "settings": {
    "paymentThreshold": 500000
  }
}
```

---

## Admin API

All `/api/admin/*` routes are protected by `IPAccessWhitelistMiddleware` (`api.adminIpWhitelist`, defaulting to localhost only).

- `GET /api/admin/stats/gc` — Returns `.NET` GC counts (`gcGen0`, `gcGen1`, `gcGen2`) and `memAllocated`.
- `POST /api/admin/forcegc` — Triggers a full Gen 2 garbage collection (`Ok`).
- `GET /api/admin/miners/<address>/getbalance` — Returns the current database balance in satoshis (`long`).
- `GET /api/admin/miners/<address>/settings` — Reads miner settings without IP verification.
- `POST /api/admin/miners/<address>/settings` — Updates miner settings (`{ "paymentThreshold": 500000 }`) without miner IP verification.

---

## Prometheus Metrics (`/metrics`)

Miningcore emits metrics via `System.Diagnostics.Metrics` (`Meter` name: `"Miningcore"`) and serves Prometheus text exposition (`GET /metrics`), restricted by `api.metricsIpWhitelist` (localhost only by default):

- `miningcore_pool_connections` (gauge)
- `miningcore_pool_hashrate` (gauge)
- `miningcore_shares_total` / `miningcore_valid_shares_total` / `miningcore_invalid_shares_total` (counters)
- `miningcore_rpcrequest_execution_time` (`_sum` / `_count`, label `method`)
- `miningcore_stratum_request_execution_time` (`_sum` / `_count`, label `method`)
- `miningcore_api_request_execution_time` (`_sum` / `_count`, label `request`)
