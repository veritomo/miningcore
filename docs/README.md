# Miningcore Documentation

Welcome to the [veritomo/miningcore](https://github.com/veritomo/miningcore) documentation. Miningcore is a high-performance, Linux-only, Bitcoin-only mining pool engine built on **.NET 11** (`Native AOT`) and **PostgreSQL**.

## Table of Contents

- [Architecture & Modernization Roadmap](architecture.md) — Target architecture, share storage design, PPLNS/PPS+ model, and Native AOT roadmap
- [Bitcoin Consensus, Stratum & Cryptography Reference](bitcoin-protocol.md) — Supported address formats (`P2PKH`, `P2SH`, Bech32 `v0`, Taproot `P2TR`), coinbase serialization, BIP141 SegWit blocks, BIP320 ASICBoost, and work uniqueness
- [Configuration](configuration.md) — Cluster, PostgreSQL, Minimal API, rate limiting, Stratum port, and Bitcoin pool settings
- [REST API & Metrics](api.md) — Minimal API (v1/v2), Admin API, and `System.Diagnostics.Metrics` `/metrics` exposition
- [Bitcoin Core RPC Setup](coin-daemons.md) — Recommended `bitcoind` startup flags and security guidance

## Useful Repository References

- [Example Pool Configuration (`examples/bitcoin_pool.json`)](../examples/bitcoin_pool.json)
- [Container Build (`Dockerfile`)](../Dockerfile)
