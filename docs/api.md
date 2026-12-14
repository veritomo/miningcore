# REST API & Notifications

Miningcore exposes an HTTP REST API, WebSocket notification relay, and Prometheus metrics endpoint at `http://localhost:4000` by default (configurable under `api` in `config.json`).

> **Notes:**
>
> - By default, `null` JSON properties are omitted (`api.legacyNullValueHandling: false`).
> - Rate limiting is enabled by default (`5` requests per `1s` per IP, excluding localhost, `/api/admin`, `/metrics`, and `/notifications`).
> - Pagination query parameters `page` are **0-indexed** (`page=0` is the first page).
> - CORS is enabled (`AllowAnyOrigin`, `AllowAnyMethod`, `AllowAnyHeader`).
> - In `DEBUG` builds, an OpenAPI/Swagger specification is served via NSwag.

## Endpoints

### Cluster & Utility

- `GET /api/help` — Plain-text list of all registered HTTP routes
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

### Real-Time & Metrics

- `WS /notifications` (`ws://` or `wss://`) — Live WebSocket event stream
- `GET /metrics` — Prometheus metrics (IP-whitelisted, localhost only by default)

---

## Cluster & Utility

### `GET /api/help`

Returns a newline-delimited list of active routes and HTTP methods.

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

```jsonc
{
  "pools": [
    {
      "id": "xmr1",
      "coin": {
        "type": "XMR",
        "name": "Monero",
        "symbol": "XMR",
        "family": "cryptonote",
        "algorithm": "RandomX"
      },
      "ports": {
        "3032": {
          "listenAddress": "0.0.0.0",
          "name": "CPU Mining",
          "difficulty": 7500.0,
          "varDiff": {
            "minDiff": 1000.0,
            "targetTime": 15.0,
            "retargetTime": 90.0,
            "variancePercent": 30.0
          }
        }
      },
      "paymentProcessing": {
        "enabled": true,
        "minimumPayment": 0.25,
        "payoutScheme": "PPLNS",
        "payoutSchemeConfig": {
          "factor": 2.0
        },
        "minimumPaymentToPaymentId": 1.0
      },
      "shareBasedBanning": {
        "enabled": true,
        "checkThreshold": 50,
        "invalidPercent": 50.0,
        "time": 600
      },
      "clientConnectionTimeout": 600,
      "jobRebroadcastTimeout": 0,
      "blockRefreshInterval": 500,
      "poolFeePercent": 1.0,
      "address": "43g9...",
      "poolStats": {
        "connectedMiners": 12,
        "poolHashrate": 45000,
        "sharesPerSecond": 2
      },
      "networkStats": {
        "networkType": "Mainnet",
        "networkHashrate": 2500000000.0,
        "networkDifficulty": 300000000000.0,
        "lastNetworkBlockTime": "2023-01-31T10:35:55Z",
        "blockHeight": 2810000,
        "connectedPeers": 24,
        "rewardType": "POW"
      },
      "topMiners": [
        {
          "miner": "43g9...",
          "hashrate": 12500.0,
          "sharesPerSecond": 0.5
        }
      ],
      "totalPaid": 12.5,
      "totalBlocks": 18,
      "lastPoolBlockTime": "2023-01-31T09:12:00Z",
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
      "poolHashrate": 45000,
      "connectedMiners": 12,
      "validSharesPerSecond": 2,
      "networkHashrate": 2500000000.0,
      "networkDifficulty": 300000000000.0,
      "created": "2023-01-31T10:00:00Z"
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
    "poolId": "xmr1",
    "blockHeight": 2810000,
    "networkDifficulty": 300000000000.0,
    "status": "confirmed",
    "type": "block",
    "confirmationProgress": 1.0,
    "effort": 0.85,
    "transactionConfirmationData": "bb0b42b4936cfa210da7308938ad6d2d34c5339d45b61c750c1e0be2475ec039",
    "reward": 0.6,
    "infoLink": "https://xmrchain.net/block/...",
    "hash": "bb0b42...",
    "miner": "43g9...",
    "source": "worker1",
    "created": "2023-01-31T07:41:39.664172Z"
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

> **Note:** For Ethereum-family pools, `<address>` is normalized to lowercase by the API.

### `GET /api/pools/<pool-id>/miners/<address>`

Returns current miner stats and worker performance samples directly (no outer wrapper object).

**Query Parameters:**

- `perfMode` — `Hour` (3-minute samples), `Day` (default, hourly samples), or `Month` (daily samples)

**Example Response:**

```json
{
  "pendingShares": 16000,
  "pendingBalance": 1.23,
  "totalPaid": 10.5,
  "todayPaid": 0.5,
  "lastPayment": "2023-01-31T06:00:00Z",
  "lastPaymentLink": "https://xmrchain.net/tx/...",
  "performance": {
    "created": "2023-01-31T10:07:23Z",
    "workers": {
      "worker1": {
        "hashrate": 1000,
        "sharesPerSecond": 0.0008333333333333334
      }
    }
  },
  "performanceSamples": [
    {
      "created": "2023-01-31T10:00:00Z",
      "workers": {
        "worker1": {
          "hashrate": 1000,
          "sharesPerSecond": 0.0008333333333333334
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
    "paymentThreshold": 0.5
  }
}
```

---

## Admin API

All `/api/admin/*` routes are protected by `IPAccessWhitelistMiddleware` (`api.adminIpWhitelist`, defaulting to localhost only).

- `GET /api/admin/stats/gc` — Returns `.NET` GC counts (`gcGen0`, `gcGen1`, `gcGen2`), `memAllocated`, and `maxFullGcDuration`.
- `POST /api/admin/forcegc` — Triggers a full Gen 2 garbage collection (`"Ok"`).
- `GET /api/admin/pools/<pool-id>/miners/<address>/getbalance` — Returns the current database balance (`decimal`).
- `GET /api/admin/pools/<pool-id>/miners/<address>/settings` — Reads miner settings without IP verification.
- `POST /api/admin/pools/<pool-id>/miners/<address>/settings` — Updates miner settings (`{ "paymentThreshold": 0.5 }`) without miner IP verification.

---

## WebSocket Notifications (`/notifications`)

Connect to `ws://localhost:4000/notifications` (or `wss://...` when `api.tls` is enabled) to receive live JSON events. Each message includes a lowercase `"type"` field:

| `type` | Trigger |
| --- | --- |
| `greeting` | Sent immediately upon connection (`message`) |
| `blockfound` | New block found by pool (`poolId`, `blockHeight`, `symbol`, `name`, `miner`, `minerExplorerLink`, `source`) |
| `newchainheight` | Daemon chain tip height increased (`poolId`, `blockHeight`, `symbol`, `name`) |
| `blockunlockprogress` | Confirmation progress updated (`poolId`, `blockHeight`, `progress`, `effort`) |
| `blockunlocked` | Block confirmed or orphaned (`poolId`, `blockHeight`, `status`, `blockType`, `blockHash`, `reward`, `effort`) |
| `payment` | Payout batch completed or errored (`poolId`, `amount`, `symbol`, `recipientsCount`, `txIds`, `txExplorerLinks`, `txFee`, `error`) |
| `hashrateupdated` | Miner/worker hashrate updated (`poolId`, `miner`, `worker`, `hashrate`) |

---

## Prometheus Metrics (`/metrics`)

Miningcore exports Prometheus metrics at `GET /metrics`, restricted by `api.metricsIpWhitelist` (localhost only by default).
