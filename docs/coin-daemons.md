# Bitcoin Core (`bitcoind`) RPC Setup

Miningcore connects directly to one or more synced **Bitcoin Core (`bitcoind`)** nodes over JSON-RPC. Replace placeholders in `<>` brackets with your own values and always use strong RPC credentials.

## Recommended Startup Flags

```sh
bitcoind \
  -server \
  -datadir=<data-folder-path> \
  -rpcuser=<username> \
  -rpcpassword=<password> \
  -port=8333 \
  -rpcport=8332 \
  -rpcbind=127.0.0.1 \
  -rpcallowip=127.0.0.1
```

Or equivalent settings in `bitcoin.conf`:

```ini
server=1
rpcuser=<username>
rpcpassword=<password>
rpcbind=127.0.0.1
rpcallowip=127.0.0.1
rpcport=8332
```

## Operational Notes

- **Template polling:** Miningcore polls `getblocktemplate` (`rules: ["segwit"]`) according to each pool's `blockRefreshInterval` (e.g., `500` ms in [`examples/bitcoin_pool.json`](../examples/bitcoin_pool.json)).
- **Wallet & payouts:** If `paymentProcessing.enabled` is `true`, the configured Bitcoin Core node must have a loaded wallet with unlocked funds for `sendmany` payouts and private keys/ownership checked at startup via `validateaddress` / `getaddressinfo`.
- **Network selection:** Miningcore automatically detects `main`, `test` (`testnet3` / `testnet4`), `signet`, or `regtest` from `getblockchaininfo` and decodes the configured pool `address` (`P2PKH`, `P2SH`, Bech32 `bc1q...`, or Bech32m Taproot `bc1p...`) for the matching network.
- **Security:** Never expose `-rpcbind=0.0.0.0` publicly without strict `-rpcallowip` rules and host firewall restrictions. Use `http2: true` and `ssl: true` in `daemons[]` if connecting over a TLS reverse proxy across hosts.
