# SkyNova encrypted artifact format (`.snx`, version 1)

Implemented by `SkyNova.Security.Encryption.AesGcmArtifactEncryptor`. Encryption is applied after compression
(`db.bak.zst` → `db.bak.zst.snx`). All integers are big-endian.

## Header

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Magic, ASCII `SKYNOVA1` |
| 8 | 1 | Format version (`0x01`) |
| 9 | 1 | `L` = key id length in bytes (1..255) |
| 10 | L | Key id, UTF-8 (e.g. `k-3f9a0c12d4e5`) – looked up in the `KeyVault` |
| 10+L | 32 | Random per-file salt |
| 42+L | 4 | Plaintext chunk size `C` (1 MiB = `0x00100000`; readers accept 16 B .. 16 MiB) |

`H = SHA-256(header bytes)` (all bytes above).

## Chunks

Immediately follow the header until end of file:

| Size | Field |
|---|---|
| 4 | `n` = ciphertext length (0..C) |
| 12 | Nonce = 4-byte random per-file prefix ‖ 8-byte chunk counter (0, 1, 2, …) |
| n | AES-256-GCM ciphertext |
| 16 | GCM tag |

* Every chunk except the last has `n = C`. The last chunk is encrypted with the *final* flag; an empty input
  produces a single empty final chunk. Exact multiples of `C` end with a full-size final chunk (no empty trailer).
* Key: `subkey = HKDF-SHA256(ikm = 32-byte master key, salt = header salt, info = "skynova-archive-v1", L = 32)`.
  A fresh salt per file means a fresh subkey per file, so the nonce counter never repeats under a key.
* AAD of chunk `i`: `H (32 bytes) ‖ i (8 bytes) ‖ final (1 byte: 0x01 for the last chunk, else 0x00)`.

## Validation rules (decrypt / verify)

1. Magic, version, key id and chunk size must be valid; the key must exist in the vault.
2. Each record's nonce counter must equal its index and the prefix must be constant.
3. A record is treated as final if and only if it ends exactly at end of file; a short record anywhere else is an error.
4. Every tag must verify with the AAD above. Consequences:
   * header modification → `H` changes → every chunk fails;
   * reordering / dropping chunks → index mismatch → failure;
   * truncation at a chunk boundary → the new last chunk was not encrypted as final → failure;
   * truncation inside a record or a missing final chunk → failure;
   * appended bytes → the real final chunk is no longer last → failure;
   * wrong key → failure.
5. `DecryptAsync` writes only authenticated chunks to `destination.part`, deletes the `.part` on any failure and renames
   it atomically to the destination after the final chunk verified. Existing destinations are never overwritten.
   `VerifyAsync` performs the same checks without writing plaintext anywhere.

## Keys and recovery kits

* Data keys: 32 random bytes, id `k-` + 12 hex chars, fingerprint = first 16 hex chars of SHA-256(key). Stored as JSON in
  the `ISecretStore` under `archive-key:{id}` (protected by DPAPI LocalMachine on Windows).
* Recovery kit (`KeyVault.ExportRecoveryKitAsync`): JSON with `format = "skynova-recovery-kit"`, `version = 1`,
  `createdUtc`, `kdf { algorithm = "PBKDF2-HMAC-SHA256", iterations = 600000, salt (16 bytes, base64) }`,
  `cipher = "AES-256-GCM"`, a `verifier` blob and `keys[] { id, name, createdUtc, fingerprint, nonce, ciphertext, tag }`.
  Each key is wrapped with the passphrase-derived KEK using AAD `skynova-recovery-kit-v1|key|{id}|{fingerprint}`; the
  verifier uses AAD `skynova-recovery-kit-v1|verifier`. Plaintext keys are never written. Passphrases must be at least
  12 characters. Import authenticates every key (and its fingerprint) before storing any of them.
