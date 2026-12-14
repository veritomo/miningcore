# Configuration

Miningcore reads configuration from a JSON file passed via `-c` / `--config` and validates it against [`config.schema.json`](../src/Miningcore/config.schema.json) on startup.

Ready-to-adapt pool configs for several coins are available in [`examples/`](../examples).

## Command-Line Options

```sh
./Miningcore -c config.json
```

| Flag | Description |
| --- | --- |
| `-c \| --config <configfile>` | Path to `config.json` |
| `-dc \| --dumpconfig` | Dump parsed configuration as JSON |
| `-rs <recoveryfile>` | Import lost shares from a share recovery file |
| `-gcs \| --generate-config-schema <outputfile>` | Generate JSON schema from config classes |
| `-v \| --version` | Print version information |

---

## Annotated Cluster & Pool Configuration (`config.json`)

> **Important:**
>
> - `paymentProcessing.interval` at the cluster level is in **seconds** (default `600`), *not* milliseconds.
> - `shareRecoveryFile` is a **top-level property** on the root object (default `"recovered-shares.txt"`), *not* inside `paymentProcessing`.

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/veritomo/miningcore/master/src/Miningcore/config.schema.json",
  // Optional cluster metadata
  "clusterName": "eu1",
  "instanceId": 1, // Required (> 0) when running multiple instances against one DB
  "coinTemplates": [
    // Optional extra coin definition JSON files (loaded after built-in coins.json)
  ],
  "shareRecoveryFile": "recovered-shares.txt",

  "logging": {
    "level": "info", // trace, debug, info, warn, error, fatal
    "enableConsoleLog": true,
    "enableConsoleColors": true,
    "logFile": "core.log", // null or empty to log to stdout only
    "apiLogFile": "api.log",
    "logBaseDirectory": "/var/log/miningcore",
    "perPoolLogFile": false,
    "gpdrCompliant": false // Redact client IP addresses in logs
  },

  "banning": {
    "manager": "Integrated", // "Integrated" or "IpTables"
    "banOnJunkReceive": true,
    "banOnInvalidShares": false,
    "banOnLoginFailure": false
  },

  "notifications": {
    "enabled": false,
    "email": {
      "host": "smtp.example.com",
      "port": 587,
      "user": "user",
      "password": "password",
      "fromAddress": "info@yourpool.org",
      "fromName": "Pool Support"
    },
    "pushover": {
      "enabled": false,
      "user": "",
      "token": ""
    },
    "admin": {
      "enabled": false,
      "emailAddress": "admin@example.com",
      "notifyBlockFound": true,
      "notifyPaymentSuccess": true
    }
  },

  "persistence": {
    "postgres": {
      "host": "127.0.0.1",
      "port": 5432,
      "user": "miningcore",
      "password": "yourpassword",
      "database": "miningcore",
      "tls": false,
      "tlsCert": "",
      "tlsKey": "",
      "tlsPassword": "",
      "tlsNoValidate": false,
      "commandTimeout": 300,
      "enableLegacyTimestamps": null // Auto-detected if omitted
    }
  },

  "paymentProcessing": {
    "enabled": true,
    "interval": 600, // Payout check interval in SECONDS
    "coinbaseString": "Miningcore" // Optional tag inserted in coinbase tx
  },

  "api": {
    "enabled": true,
    "listenAddress": "127.0.0.1", // Use "*" to listen on all interfaces
    "port": 4000,
    "tls": {
      "enabled": false,
      "tlsPfxFile": "",
      "tlsPfxPassword": ""
    },
    "adminIpWhitelist": [ "127.0.0.1" ], // Localhost is always allowed
    "metricsIpWhitelist": [ "127.0.0.1" ],
    "legacyNullValueHandling": false, // Set true to include null properties in JSON
    "rateLimiting": {
      "disabled": false,
      "rules": [
        {
          "Endpoint": "*",
          "Period": "1s",
          "Limit": 5
        }
      ],
      "ipWhitelist": [ "127.0.0.1" ]
    }
  },

  "statistics": {
    "updateInterval": 60, // Seconds
    "hashrateCalculationWindow": 10, // Minutes
    "gcInterval": 1, // Hours
    "cleanupDays": 30 // Days of stats to retain
  },

  // Optional solver tuning
  "equihashMaxThreads": 1, // Each thread uses ~1 GB RAM
  "cryptonightMaxThreads": 1, // Set to -1 to match CPU core count

  "pools": [
    {
      // Do NOT rename id after collecting shares in production
      "id": "dash1",
      "enabled": true,
      "coin": "dash", // Key from src/Miningcore/coins.json
      "address": "XgmfWd5DXWGcYhxPcDPUJk44Cnh2e8tZk7",
      // "pubKey": "...", // Required for POS coins only
      "rewardRecipients": [
        {
          "address": "XgmfWd5DXWGcYhxPcDPUJk44Cnh2e8tZk7",
          "percentage": 1.5
          // "type": "op" // Optional recipient type
        }
      ],
      "blockRefreshInterval": 400, // Milliseconds between daemon polls (0 to disable when using ZMQ)
      "jobRebroadcastTimeout": 10, // Seconds before rebroadcasting current job (0 to disable)
      "clientConnectionTimeout": 600, // Seconds before dropping idle miners
      "enableInternalStratum": true,
      "vardiffIdleSweepInterval": 60, // Seconds between idle vardiff sweeps

      "banning": {
        "enabled": true,
        "time": 600, // Seconds
        "invalidPercent": 50,
        "checkThreshold": 50
      },

      "ports": {
        "3052": {
          "listenAddress": "0.0.0.0",
          "name": "ASIC Mining",
          "difficulty": 0.02,
          "tls": false,
          "tlsAuto": false, // Sniff TLS handshake vs plain Stratum
          "tlsPfxFile": "/var/lib/certs/mycert.pfx",
          "tlsPfxPassword": "",
          "tcpProxyProtocol": {
            "enable": false,
            "mandatory": false,
            "proxyAddresses": [ "127.0.0.1" ]
          },
          "varDiff": {
            "minDiff": 0.01,
            "maxDiff": null, // null uses network difficulty as upper bound
            "targetTime": 15, // Target seconds between shares
            "retargetTime": 90, // Retarget interval in seconds
            "variancePercent": 30, // Allowed targetTime variance (1-100)
            "maxDelta": 500
          }
        }
      },

      // Multiple redundant daemons are recommended
      // See https://en.bitcoin.it/wiki/Data_directory
      "daemons": [
        {
          "host": "127.0.0.1",
          "port": 9998,
          "user": "user",
          "password": "password",
          "ssl": false,
          "http2": false,
          // "category": "wallet", // Used by Monero for monero-wallet-rpc
          // "httpPath": "",
          // Bitcoin & Cryptonote ZMQ instant block notify (-zmqpubhashblock):
          "zmqBlockNotifySocket": "tcp://127.0.0.1:15101",
          "zmqBlockNotifyTopic": "hashblock"
        }
      ],

      "paymentProcessing": {
        "enabled": true,
        "minimumPayment": 0.01, // In coin base units (e.g. BTC, not Satoshis)
        "payoutScheme": "PPLNS", // Supported: "PPLNS", "PROP", "SOLO"
        "payoutSchemeConfig": {
          "factor": 2.0 // PPLNS window multiplier
        }
      }
    }
  ]
}
```

---

## Coin-Family Specific Options

Depending on the `family` of the selected `coin` in `coins.json`, additional properties are supported on the pool, daemon, or pool `paymentProcessing` objects:

### Bitcoin Family

- **Pool:** `addressType` (`Legacy`, `BechSegwit`, `BCash`), `maxActiveJobs` (default `12`), `hasLegacyDaemon`, `hasBrokenSendMany`, `coinbaseTxComment`, `btStream`, `gbtArgs`
- **Daemon:** `minimumConfirmations`, `zmqBlockNotifySocket`, `zmqBlockNotifyTopic`
- **Pool `paymentProcessing`:** `walletPassword`, `minersPayTxFees`

### Equihash Family (e.g., Zcash, Flux, Bitcoin Gold)

- **Pool:** `z-address` (shielded pool address required for payouts), `gbtArgs`

### Cryptonote Family (Monero)

- **Pool:** `randomXRealm`, `randomXFlagsOverride`, `randomXFlagsAdd`, `randomXVMCount` (`-1` for CPU core count), `btStream`
- **Daemon:** `category: "wallet"` on the `monero-wallet-rpc` entry; `zmqBlockNotifySocket`, `zmqBlockNotifyTopic` on `monerod`
- **Pool `paymentProcessing`:** `minimumPaymentToPaymentId`

### Ethereum PoW Family (e.g., `ethereum-pow`, `callisto`)

- **Pool:** `dagDir`, `chainTypeOverride` (e.g., `Ethereum`, `Main`, `MainPow`, `EtherOne`, `Pink`), `btStream`
- **Daemon:** `portWs`, `httpPathWs`, `sslWs`, `notifyWorkUrl`
- **Pool `paymentProcessing`:** `keepTransactionFees`, `keepUncles`, `gas`, `maxFeePerGas`, `blockSearchOffset` (default `50`)

### Ergo Family

- **Pool:** `maxActiveJobs`, `extraNonce1Size`, `btStream`
- **Daemon:** `apiKey` (cleartext Ergo node API key)
- **Pool `paymentProcessing`:** `walletPassword`, `minimumConfirmations`
