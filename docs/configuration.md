# Configuration

Miningcore reads configuration from a JSON file passed via `-c` / `--config`, deserialized with source-generated `System.Text.Json` (`MiningcoreJsonContext`) and validated on startup.

See [`examples/bitcoin_pool.json`](../examples/bitcoin_pool.json) for a ready-to-adapt Bitcoin configuration.

## Command-Line Options

```sh
./Miningcore -c config.json
```

| Flag | Description |
| --- | --- |
| `-c \| --config <configfile>` | Path to `config.json` |
| `-dc \| --dumpconfig` | Parse configuration and print normalized JSON |
| `-rs <recoveryfile>` | Import lost shares from a share recovery file |
| `-v \| --version` | Print version information |
| `-? \| -h \| --help` | Print help information |

---

## Annotated Cluster & Pool Configuration (`config.json`)

> **Important:**
>
> - `paymentProcessing.interval` at the cluster level is in **seconds** (default `600`), *not* milliseconds.
> - `shareRecoveryFile` is a **top-level property** on the root object (default `"recovered-shares.txt"`), *not* inside `paymentProcessing`.
> - Pool payout `address` format (`1...`, `3...`, `bc1q...`, `bc1p...`, or testnet/regtest/signet equivalents) is auto-detected against `bitcoind`'s active chain (`getblockchaininfo`).

```jsonc
{
  // Optional cluster metadata
  "clusterName": "eu1",
  "instanceId": 1, // 4-bit node id (1..15) required when clustering multiple instances
  "shareRecoveryFile": "recovered-shares.txt",

  "logging": {
    "level": "info", // trace, debug, info, warn, error, fatal
    "enableConsoleLog": true,
    "enableConsoleColors": true,
    "gpdrCompliant": false // Redact client IP addresses in logs
  },

  "banning": {
    "enabled": true,
    "banOnJunkReceive": true,
    "banOnInvalidShares": false,
    "banOnLoginFailure": false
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
      "commandTimeout": 300
    }
  },

  "paymentProcessing": {
    "enabled": true,
    "interval": 600, // Payout check interval in SECONDS
    "coinbaseString": "Miningcore" // Optional tag inserted in coinbase scriptSig (subject to [2..100] byte consensus cap)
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
    "rateLimiting": {
      "enabled": true,
      "permitLimit": 120,
      "windowSeconds": 60
    }
  },

  "statistics": {
    "updateInterval": 60, // Seconds
    "hashrateCalculationWindow": 10, // Minutes
    "gcInterval": 1, // Hours
    "cleanupDays": 30 // Days of stats to retain
  },

  "pools": [
    {
      // Do NOT rename id after collecting shares in production
      "id": "btc-1",
      "enabled": true,
      "address": "bc1q...", // Supports Legacy P2PKH, P2SH, Bech32 (v0), and Taproot Bech32m (v1)
      "rewardRecipients": [
        {
          "address": "bc1q...",
          "percentage": 1.0
        }
      ],
      "maxActiveJobs": 4, // Active job window kept for stale-share acceptance
      "minimumConfirmations": 102, // Optional override for coinbase maturity
      "blockRefreshInterval": 500, // Milliseconds between getblocktemplate polls
      "jobRebroadcastTimeout": 10, // Seconds before rebroadcasting current job (0 to disable)
      "clientConnectionTimeout": 600, // Seconds before dropping idle miners
      "vardiffIdleSweepInterval": 60, // Seconds between idle vardiff sweeps
      // Optional custom getblocktemplate RPC params override:
      // "gbtArgs": [ { "rules": [ "segwit" ] } ],

      "banning": {
        "enabled": true,
        "time": 600, // Seconds
        "invalidPercent": 50,
        "checkThreshold": 50
      },

      "ports": {
        "3333": {
          "listenAddress": "0.0.0.0",
          "name": "ASIC Mining",
          "difficulty": 1024,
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
            "minDiff": 512,
            "maxDiff": null, // null uses network difficulty as upper bound
            "targetTime": 15, // Target seconds between shares
            "retargetTime": 90, // Retarget interval in seconds
            "variancePercent": 30, // Allowed targetTime variance (1-100)
            "maxDelta": 500
          }
        }
      },

      // Multiple redundant Bitcoin Core daemons are recommended
      "daemons": [
        {
          "host": "127.0.0.1",
          "port": 8332,
          "user": "user",
          "password": "password",
          "ssl": false,
          "http2": false,
          "httpPath": ""
        }
      ],

      "paymentProcessing": {
        "enabled": true,
        "minimumPayment": 0.001, // In BTC (not Satoshis)
        "payoutScheme": "PPLNS", // Planned: "PPS+" alongside "PPLNS"
        "payoutSchemeConfig": {
          "factor": 2.0 // PPLNS window multiplier
        }
        // Optional BTC pool paymentProcessing properties (via JsonExtensionData):
        // "walletPassword": "...",
        // "minersPayTxFees": false
      }
    }
  ]
}
```
