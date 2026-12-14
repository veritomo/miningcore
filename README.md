# Miningcore

[![.NET](https://github.com/veritomo/miningcore/actions/workflows/dotnet.yml/badge.svg)](https://github.com/veritomo/miningcore/actions/workflows/dotnet.yml)
[![license](https://img.shields.io/github/license/veritomo/miningcore)](LICENSE)

## Features

- Supports clusters of pools each running individual currencies
- Ultra-low-latency, multi-threaded Stratum implementation using asynchronous I/O
- Adaptive share difficulty (`varDiff`)
- PoW validation (hashing) using native code for maximum performance
- Session management for purging DDoS/flood-initiated zombie workers
- Payment processing
- Banning system
- Live stats [API](https://github.com/veritomo/miningcore/wiki/API) on port 4000
- WebSocket streaming of notable events (blocks found, blocks unlocked, payments, etc.)
- PoW (proof-of-work) and PoS (proof-of-stake) support
- Detailed per-pool logging to console and filesystem
- Supported on Linux (production and development)

## Contributions & Security

This repository is maintainer-led with tightly restricted external contributions. Please read [CONTRIBUTING.md](CONTRIBUTING.md) (and [AGENTS.md](AGENTS.md) for AI coding agent guidelines) before opening issues or pull requests. All commits must follow Conventional Commits.

To report a security issue, see [SECURITY.md](SECURITY.md).

## Building on Debian/Ubuntu

```sh
git clone https://github.com/veritomo/miningcore
cd miningcore
```

Depending on your OS version, run either of these scripts:

```sh
./scripts/build-debian-11.sh
```

or

```sh
./scripts/build-ubuntu-22.04.sh
```

> **Note:** Native Windows is not supported for production or development. Windows developers should use Linux via [WSL](https://learn.microsoft.com/en-us/windows/wsl/) or a Linux development machine.

## Building using Docker Engine

In case you don't want to install build dependencies locally, you can build the app using the official Microsoft .NET SDK Docker image:

```sh
git clone https://github.com/veritomo/miningcore
cd miningcore
```

Then build using Docker:

```sh
docker run --rm -v $(pwd):/app -w /app mcr.microsoft.com/dotnet/sdk:6.0 /bin/bash -c 'apt update && apt install libssl-dev pkg-config libboost-all-dev libsodium-dev build-essential cmake -y --no-install-recommends && cd src/Miningcore && dotnet publish -c Release --framework net6.0 -o /app/build/'
```

This runs in a Linux container and produces a Linux build. Use a Linux host or Linux container runtime (including WSL on Windows).

### Building and Running Miningcore from a Container

> **Note:** The build scripts optimize native binaries for the CPU features of the host where the image is built (for example, AVX). Running the container on a host with a different CPU architecture can cause crashes—build the image on the same host architecture you plan to run it on.

Build the container image:

```sh
docker build -t <your_dockerhubid>/miningcore:v73-foo .
```

The container expects your configuration file mounted as `/app/config.json`:

```sh
docker run -d \
    -p 4000:4000 \
    -p 4066:4066 \
    -p 4067:4067 \
    --name mc \
    -v "$(pwd)/config_prod.json:/app/config.json" \
    --restart=unless-stopped \
    <your_dockerhubid>/miningcore:v73-foo
```

To clean up unused Docker images and containers afterwards:

```sh
docker system prune -af
```

## Running Miningcore

### Supported OS

Linux is the only supported operating system for both production and development. Windows is **not** supported; Windows developers should use Linux via [WSL](https://learn.microsoft.com/en-us/windows/wsl/) or a dedicated Linux dev box. Please do not file issues related to running or building natively on Windows.

### Database Setup

Miningcore currently requires PostgreSQL 10 or higher.

Run PostgreSQL's `psql` tool:

```sh
sudo -u postgres psql
```

In `psql`, execute:

```sql
CREATE ROLE miningcore WITH LOGIN ENCRYPTED PASSWORD 'your-secure-password';
CREATE DATABASE miningcore OWNER miningcore;
```

Quit `psql` with `\q`.

Import the database schema:

```sh
sudo -u postgres psql -d miningcore -f src/Miningcore/Persistence/Postgres/Scripts/createdb.sql
```

#### Advanced Setup

If you are planning to run a multipool cluster, the simple setup might not perform well enough under high load. In that case, you are strongly advised to use PostgreSQL 11 or higher. After performing the basic setup steps above, apply the partitioning script:

> **Warning:** The following step deletes all recorded shares. Do **not** run this on a production pool unless you back up your `shares` table using `pg_dump` first.

```sh
sudo -u postgres psql -d miningcore -f src/Miningcore/Persistence/Postgres/Scripts/createdb_postgresql_11_appendix.sql
```

After executing the command, your `shares` table is a [list-partitioned table](https://www.postgresql.org/docs/11/ddl-partitioning.html), which dramatically improves query performance since almost all database operations Miningcore performs are scoped to a single pool.

The following statement must be executed **once for every new pool** you add to your cluster. Be sure to replace all occurrences of `mypool1` with the `id` of your pool from `config.json`:

```sql
CREATE TABLE shares_mypool1 PARTITION OF shares FOR VALUES IN ('mypool1');
```

Once you have done this for all of your existing pools, restore your shares from backup.

### Configuration

Create a configuration file `config.json` as described in the [Configuration wiki](https://github.com/veritomo/miningcore/wiki/Configuration).

### Start the Pool

```sh
cd build
./Miningcore -c config.json
```

## Supported Currencies

Refer to [`coins.json`](https://github.com/veritomo/miningcore/blob/master/src/Miningcore/coins.json) for the complete list.

## Caveats

### Monero

- Monero's wallet daemon (`monero-wallet-rpc`) relies on HTTP Digest authentication, which is not supported by Miningcore. Therefore `monero-wallet-rpc` must be run with `--disable-rpc-login`. Mitigate the resulting security risk by binding strictly to `127.0.0.1` or placing `monero-wallet-rpc` behind a reverse proxy such as `nginx` with basic authentication.
- Miningcore utilizes RandomX light-mode by default, which consumes **256 MB of memory per RandomX-VM**. A modern CPU handles ~50 shares per second in this mode.
- If you run into throughput limits, increase the number of RandomX virtual machines in light-mode by setting `"randomXVMCount": <n>` in your pool configuration (up to your CPU core count). Alternatively, activate fast-mode by setting `"randomXFlagsAdd": "RANDOMX_FLAG_FULL_MEM"`. Fast-mode increases performance by ~10x but requires roughly **3 GB of RAM per RandomX-VM**.

### Zcash

- Pools need both a transparent address (`address`) and a shielded address (`"z-address"` in the pool configuration).
- The first configured `zcashd` daemon must control the private keys for both the `t-addr` and the `z-addr`.
- To increase share processing throughput, increase `"equihashMaxThreads"` on the cluster configuration object. Each additional thread increases peak memory consumption by ~1 GB.
- Miners may use either `t-addresses` or `z-addresses` when connecting to the pool.

### Vertcoin

- Copy `verthash.dat` from your Vertcoin blockchain data directory to your Miningcore server.
- Add `"vertHashDataFile": "/path/to/verthash.dat"` to your Vertcoin pool configuration.

## API

Miningcore includes an integrated REST API, WebSocket notification stream, and Prometheus metrics endpoint. See the [API wiki](https://github.com/veritomo/miningcore/wiki/API) for details.

## Running a Production Pool

A public production pool requires a web frontend for miners to view hashrate, blocks, and payouts. Miningcore does not bundle a frontend, though several community projects can be used as a starting point.

Linux is the only supported platform for running Miningcore.
