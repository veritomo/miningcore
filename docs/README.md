# Miningcore Documentation

Welcome to the [veritomo/miningcore](https://github.com/veritomo/miningcore) documentation. Miningcore is a high-performance, multi-currency mining pool engine built on .NET 6 and PostgreSQL.

## Table of Contents

- [Configuration](configuration.md) — Cluster, database, API, Stratum port, and coin-specific settings
- [REST API & Notifications](api.md) — REST API (v1/v2), Admin API, WebSocket event stream, and Prometheus metrics
- [Coin Daemon & Wallet RPC](coin-daemons.md) — Example daemon and wallet RPC startup flags

## Useful Repository References

- [Example Pool Configurations](../examples)
- [Supported Coin Templates (`coins.json`)](../src/Miningcore/coins.json)
- [JSON Config Schema (`config.schema.json`)](../src/Miningcore/config.schema.json)
