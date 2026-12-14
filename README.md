# Miningcore

[![.NET](https://github.com/veritomo/miningcore/actions/workflows/dotnet.yml/badge.svg)](https://github.com/veritomo/miningcore/actions/workflows/dotnet.yml)
[![license](https://img.shields.io/github/license/veritomo/miningcore)](LICENSE)

High-performance, Linux-only, **Bitcoin-only** mining pool engine built on **.NET 11 / C# 15** with **Native AOT** compilation and PostgreSQL persistence.

## Features

- **Bitcoin-only (`SHA256d`)**: Pure managed cryptographic and consensus implementation (`Span<byte>`, `SHA256.HashData`, `BinaryPrimitives`) with zero third-party blockchain dependencies
- **Full Bitcoin address support**: Legacy P2PKH (`1...`), Wrapped/Nested SegWit & P2SH (`3...`), Native SegWit v0 Bech32 (`bc1q...`), and Taproot v1 Bech32m (`bc1p...`) (plus testnet/regtest/signet)
- **Stratum V1 & Overt ASICBoost (BIP320)**: `System.IO.Pipelines` ingress, source-generated `System.Text.Json`, version-rolling validation, and disjoint 32-bit `ExtraNonce1` partitioning
- **Adaptive share difficulty (`varDiff`)** with allocation-free ring buffers and automated share-based banning
- **Deterministic PPLNS payouts** (with **PPS+** planned) backed by direct `NpgsqlDataSource` / binary `COPY` persistence
- **Minimal API & Observability**: Source-generated JSON REST API on port `4000`, `System.Diagnostics.Metrics` + `/metrics` Prometheus exposition, fixed-window rate limiting, and structured console logging (`[LoggerMessage]`)
- **Native AOT Linux deployment**: Single self-contained native executable targeting chiseled Ubuntu containers (`linux-x64` / `linux-arm64`)

## Supported OS

Linux is the **only** supported operating system for both production and development. Windows is not supported; Windows developers should use Linux via [WSL](https://learn.microsoft.com/en-us/windows/wsl/) or a dedicated Linux machine.

## Building from Source (Linux)

### Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- `clang` and `zlib1g-dev` (required only for Native AOT compilation)

### Build, Test & Publish

```sh
git clone https://github.com/veritomo/miningcore
cd miningcore

dotnet restore src
dotnet build --no-restore src
dotnet test --no-restore --no-build src

# Smoke-test configuration loading
dotnet run --project src/Miningcore -- --dumpconfig -c examples/bitcoin_pool.json
```

Publish a standalone Native AOT binary (`linux-x64` or `linux-arm64`):

```sh
dotnet publish src/Miningcore/Miningcore.csproj -c Release -r linux-x64 -p:StripSymbols=true -o ./publish
./publish/Miningcore -c config.json
```

## Building & Running with Docker

The [Dockerfile](Dockerfile) builds a stripped Native AOT binary in `mcr.microsoft.com/dotnet/sdk:11.0-noble` and runs it inside `mcr.microsoft.com/dotnet/runtime-deps:11.0-noble-chiseled` with a default entrypoint of `/app/Miningcore -c /app/config.json`.

```sh
docker build -t miningcore:latest .

docker run -d \
    --name miningcore \
    -p 3333:3333 \
    -p 4000:4000 \
    -v "$(pwd)/config.json:/app/config.json:ro" \
    --restart=unless-stopped \
    miningcore:latest
```

To inspect version or validate a mounted config in the container:

```sh
docker run --rm miningcore:latest --version
docker run --rm -v "$(pwd)/config.json:/app/config.json:ro" miningcore:latest --dumpconfig -c /app/config.json
```

## Database Setup

Create the PostgreSQL role, database, and schema:

```sh
sudo -u postgres psql -c "CREATE ROLE miningcore WITH LOGIN ENCRYPTED PASSWORD 'your-secure-password';"
sudo -u postgres psql -c "CREATE DATABASE miningcore OWNER miningcore;"
sudo -u postgres psql -d miningcore -f src/Miningcore/Persistence/Postgres/Scripts/createdb.sql
```

## Configuration & Documentation

Start from [`examples/bitcoin_pool.json`](examples/bitcoin_pool.json) and see the full documentation under [`docs/`](docs/README.md):

- [Architecture & Modernization Roadmap](docs/architecture.md)
- [Bitcoin Consensus, Stratum & Cryptography Reference](docs/bitcoin-protocol.md)
- [Configuration Guide](docs/configuration.md)
- [REST API & Metrics Reference](docs/api.md)
- [Bitcoin Core RPC Setup](docs/coin-daemons.md)

## Contributions & Security

This repository is maintainer-led with restricted external contributions. Read [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md) before opening issues or pull requests. All commits must follow [Conventional Commits](https://www.conventionalcommits.org/).

To report a security issue, see [SECURITY.md](SECURITY.md).
