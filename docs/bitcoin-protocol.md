# Bitcoin Consensus, Stratum & Cryptography Reference

This document specifies the Bitcoin protocol, cryptographic primitives, and Stratum work-partitioning invariants enforced by `veritomo/miningcore`. Every item below is verified by automated tests in `src/Miningcore.Tests/Blockchain/Bitcoin/`.

---

## 1. Address Formats & Coinbase `scriptPubKey` Encoding

Implemented in [`BitcoinUtils.AddressToScriptPubKey`](../src/Miningcore/Blockchain/Bitcoin/BitcoinUtils.cs). Addresses are auto-detected and validated against the daemon's active chain (`BitcoinNetwork`: `Main`, `Test`, `RegTest`, `Signet`), with `validateaddress` RPC verification at pool startup and Stratum worker authorization.

| Format | Prefix (Mainnet) | Prefix (Testnet / Signet) | Prefix (RegTest) | Standard | Generated `scriptPubKey` |
|---|---|---|---|---|---|
| **Legacy P2PKH** | `1...` (`0x00`) | `m...` / `n...` (`0x6f`) | `m...` / `n...` (`0x6f`) | Base58Check | `OP_DUP (0x76) OP_HASH160 (0xa9) 0x14 <20B> OP_EQUALVERIFY (0x88) OP_CHECKSIG (0xac)` |
| **Wrapped/Nested SegWit & P2SH** | `3...` (`0x05`) | `2...` (`0xc4`) | `2...` (`0xc4`) | Base58Check (BIP16) | `OP_HASH160 (0xa9) 0x14 <20B> OP_EQUAL (0x87)` |
| **Native SegWit v0 (P2WPKH / P2WSH)** | `bc1q...` | `tb1q...` | `bcrt1q...` | Bech32 (BIP173, `const = 1`) | `OP_0 (0x00) <0x14|0x20> <20B|32B>` |
| **Taproot v1 (P2TR)** | `bc1p...` | `tb1p...` | `bcrt1p...` | Bech32m (BIP350 / BIP341, `const = 0x2bc830a3`) | `OP_1 (0x51) 0x20 <32B>` |
| **Future Witness v2–v16** | `bc1...` | `tb1...` | `bcrt1...` | Bech32m (BIP350) | `<0x52..0x60> <len 2..40> <program>` |

Validation rules enforced:
- Base58Check rejects invalid lengths (`!= 21` payload bytes + `4` checksum bytes) and mismatches against double-SHA256 checksum or network version byte.
- Bech32 / Bech32m enforces length bounds (`8..90`), rejects mixed case, verifies HRP, rejects non-zero conversion padding bits, and enforces `const = 1` (v0) vs `const = 0x2bc830a3` (v1..16) and v0 length (`20` or `32` bytes only).

---

## 2. Work Uniqueness Across ASICs (Stratum V1 Search Space)

An ASIC miner searches the header space parameterized by:

```
Work = (JobId / nTime, VersionBits [BIP320], ExtraNonce1 [Pool], ExtraNonce2 [Miner], Nonce [32-bit])
```

Collision between two miners or cluster nodes is prevented strictly via [`BitcoinExtraNonceProvider`](../src/Miningcore/Blockchain/Bitcoin/BitcoinExtraNonceProvider.cs):
- **Total extranonce space:** `8` bytes (`ExtranoncePlaceHolderLength = 8`).
- **Pool-assigned `ExtraNonce1` (`4` bytes / 8 hex chars):**
  - Upper **4 bits**: cluster `InstanceId` (`1..15`; configured explicitly via `ClusterConfig.InstanceId` or randomly chosen non-zero `1..15` if single-node).
  - Lower **28 bits**: thread-safe monotonically increasing counter (`1..268,435,455`), assigned once per `mining.subscribe` connection.
- **Miner-controlled `ExtraNonce2` (`4` bytes / 8 hex chars):** Validated on every `mining.submit` to be exact length (`8` hex chars) so no miner can truncate or extend into neighboring fields.

---

## 3. Coinbase Transaction & BIP141 SegWit Block Serialization

Implemented in [`BitcoinJob`](../src/Miningcore/Blockchain/Bitcoin/BitcoinJob.cs):

### Coinbase `scriptSig` (BIP34) & BIP54 Compliance
1. **BIP34 Block Height:** Minimally encoded signed little-endian CScriptNum (`WriteScriptPushInt`).
2. **Optional `coinbaseaux.flags`:** Validated hex bytes from `getblocktemplate` (capped at 32 bytes) pushed via `WriteScriptPushData`.
3. **Creation Timestamp** (Unix seconds, CScriptNum) + explicit push-data opcode (`0x08`) matching the 8-byte extranonce space so the full coinbase parses cleanly as valid Bitcoin Script (`decoderawtransaction`).
4. **`ExtraNonce1` (4 bytes) + `ExtraNonce2` (4 bytes)** inserted at the coinbase split point.
5. **Coinbase Pool Tag** (`WriteScriptPushData(coinbaseString)`).
6. **Consensus Bounds:** Total `scriptSig` length is strictly checked to lie within **`[2, 100]` bytes**.
7. **BIP54 Inputs/Locktime:** Sets coinbase input `nSequence = 0xfffffffe` and `nLockTime = height - 1`.
8. **Startup Self-Check:** Verifies the first assembled sample coinbase via `bitcoind`'s `decoderawtransaction` RPC before mining work is dispatched.

### Dual Serialization (`txid` vs Block Witness — BIP141) & Submission Safety
Per **BIP141** and **BIP22/23** (`getblocktemplate` with `rules: ["segwit"]`):
- **Mandatory GBT Rules:** Rejects templates with unsupported `'!'-prefixed` mandatory BIP22 rules, invalid 64-char hex `previousblockhash`/`target`, or missing `bits`/`curtime`.
- **Merkle Root / Share Check (`txid`):** Uses **non-witness** coinbase serialization (`version | inputs | outputs | locktime`), where `outputs` places `default_witness_commitment` (0 satoshis) before the pool payout output when present.
- **Block Submission (`submitblock`):** When `default_witness_commitment` is present, [`BitcoinJob.SerializeBlock`](../src/Miningcore/Blockchain/Bitcoin/BitcoinJob.cs) emits the **witness-encoded** coinbase:
  ```
  version (4B) || marker (0x00) || flag (0x01) || inputs_and_outputs || witness_stack (0x01, 0x20, 32 zero bytes) || locktime (4B)
  ```
  followed by raw block transactions (which `bitcoind` supplies with witnesses in `getblocktemplate`), batched with `preciousblock` and confirmed via `getblock` (treating `"duplicate"` as already received).
- **Emergency Disk Backup:** If `submitblock` fails due to a daemon/RPC error, the raw block hex is saved to `block-<height>-<hash>.hex` alongside `ShareRecoveryFile` for manual `bitcoin-cli submitblock` recovery.

---

## 4. Block Header, Merkle Tree, BIP320 ASICBoost & Target Math

1. **80-Byte Block Header Layout** (`stackalloc byte[80]`, little-endian fields):
   - `0..4`: `nVersion = (template.Version & ~mask) | (versionBits & mask)` (BIP320 pool mask `0x1fffe000`)
   - `4..36`: `hashPrevBlock` (32 bytes, byte-reversed from RPC display hex)
   - `36..68`: `hashMerkleRoot` (`Sha256D` tree over `[coinbase_txid, tx1_txid, ...]` computed in [`MerkleTree.WithFirst`](../src/Miningcore/Crypto/MerkleTree.cs))
   - `68..72`: `nTime` (checked within `[BlockTemplate.MinTime, now + 7200]`, falling back to `CurTime` if `MinTime == 0`)
   - `72..76`: `nBits` (compact target parsed little-endian)
   - `76..80`: `nNonce`
2. **Duplicate-Share Key:** Includes `(ExtraNonce1, ExtraNonce2, nTime, nNonce, VersionBits)` so ASICBoost miners rolling BIP320 version bits on the same nonce are accepted cleanly while identical tuples are rejected.
3. **Target & Difficulty:** Block candidate threshold is an allocation-free unsigned 256-bit comparison (`BitcoinUtils.IsLessThanOrEqual256`) between `Sha256D(header)` (internal little-endian) and the 256-bit block target; pool `Diff1` uses `0x00ffff0000000000000000000000000000000000000000000000000000`.
