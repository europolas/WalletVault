# Encrypted Monero cross-PC exchange

This protocol is separate from the public Bitcoin/EVM/TRON/Solana payment JSON.
Windows 0.3.41 and Phone 0.3.19 implement the matched Settings workflow,
`monero_pc::cross_pc` core, and manual CLI. Phone 0.3.19 recognizes the separate
`monero_exchange_images` approval. This protocol is absent from the qualified
0.3.40 package. Qualification results and remaining physical-device limitations
are recorded separately; implementation alone is not hardware validation.

## Prerequisites and trust

Both PCs must independently possess the same financial Monero account in their
own double-encrypted WalletVault record, with their own protected profile and
phone pairing. Restoring a full encrypted financial backup is the existing way
to provision another PC; the exchange is not a backup or a private-key export.
Vault UUIDs may differ; the account address must match. Offline signing is Local.
The online side additionally passes the production `--memory-manual` snapshot /
checkpoint / acknowledgement test used by SFTP storage. This proves the memory
transport, not a live SFTP server or physical device.

The offline PC needs its **own** usable protected private-view state. `list`
reports `view_state: ready | not_initialized | repair_required`. When absent,
`initialize_view` obtains it from that PC's financial record using explicit
MoneroView phone authorization and the PC password, without any network call.
Existing unreadable or wrong-account state is never silently discarded: restore
a valid protected backup. A corrupt file is not an initialized state.

A new exchange passphrase is supplied independently on both PCs. Generate at
least 24 random bytes encoded as Base64 in the explicit local dialog. It must
never be stored in drafts, logs, the descriptor or an export file. The core accepts
20–1024 UTF-8 bytes and rejects reuse of the PC password. Argon2id slows guessing;
it cannot give a weak user-chosen passphrase the entropy of a generated secret.
Transfer the public descriptor separately from the secret. The descriptor reveals
the Monero account address, session ID and expiry, never a private view/spend key.

The online PC must use a trusted synchronized mainnet daemon, normally the
app-managed local official monerod. Offline ownership and amount validation does
not prove chain inclusion, global output indices, maturity, decoy selection quality,
latest spent status or PoW. These chain properties require the mandatory online
checks; a malicious online OS/daemon can still cause privacy loss or denial of
service. This is not an SPV or compromised-administrator guarantee.

## State and cryptographic boundaries

One session permits one payment. A fixed Argon2id profile (`m65536,t3,p4,v19`),
random 32-byte salt, domain-separated HMAC and XChaCha20-Poly1305 protect each
private packet. The authenticated descriptor binds address, mainnet, session ID
and the 24-hour lifetime. AEAD binds descriptor hash, direction-specific packet
kind, sequence, session, nonce, format and version. Neither RPC URLs nor a view
key are accepted from a packet. Metadata allocation and plaintext/ciphertext
sizes are bounded before use.

Stages are outputs → images → payment → signed. The protected per-session state
retains output context and exact packet digests. A whole-operation CLI profile
lock and revision CAS reject stale completion. State and the exact reply
ciphertext commit before the result is emitted. Replayed/out-of-order imports
fail. `last` recovers the exact ciphertext without repeating a financial callback;
`recover_signed` freshly verifies the originally imported signed result.
`abort` clears the derived session key and private context while preserving an ID
tombstone until session expiry; re-importing the same descriptor cannot reset
that state. Before begin/join, only well-formed authenticated expired owned
state is pruned (strictly now > expiry). At most 1024 unexpired persisted
sessions are retained per profile; capacity is checked before creating state.
Unknown, unreadable or misnamed files are not deleted. Correct PC time is
required: expired descriptors still fail join/load, and altered expiry changes
the authenticated descriptor/key context. OS/profile rollback and replacing/
deleting this ledger are outside this protection.

The online supplied outgoing view seed is confidential output-derivation material. CLSAG secret nonces and pseudo-output masks are independently sampled with the offline OsRng; the supplied seed does not choose a spending-signature nonce. The one-payment session policy does not globally prove seed uniqueness across different malicious-peer sessions. Reuse can have adverse privacy effects described by the SDK; malicious online view/key-image holders are not within a guarantee of wallet privacy.

The output request contains actual block bytes, every non-miner transaction's
pruned V2 bytes and prunable hash, initial global output index, and selected
output claims. Every V2 transaction hash is checked against the block before
scanning. The offline SDK scanner uses only that PC's own protected view pair.
It independently derives output ownership, key offset, decrypted amount, mask /
commitment and subaddress, then compares transaction/output IDs, global index,
lock, height and miner status. Duplicate keys/IDs and possible burning-bug outputs
are rejected. The native adapter intentionally omits non-economic payment-ID and
arbitrary metadata; these do not become signing dependencies.

Only the financial callback receives the private spend scalar. It derives each
one-time spend scalar and the official wallet2-compatible single-member classic
ring-signature proof over the key-image bytes. The outer authenticated transcript
also binds the specific output IDs and original request digest. This proof is
spend-status disclosure, not a payment approval; the phone has a distinct
`monero_exchange_images` purpose with session, 64-hex digest and output count.
Canonical scalars, non-identity prime-subgroup images, proof/output binding,
counts and ordering are checked before online import. Stock view-only wallet2
accepted the produced proof in the disposable interoperability test.

The offline signer reconstructs the transaction from the typed recipient, amount,
fee and selected verified inputs. It verifies the real ring's index, key and
commitment, uses its **own** change view pair, and requires an identical unsigned
transaction digest and necessary fee. It never trusts an imported opaque
SignableTransaction as an economic description. The phone independently approves
the ordinary typed Monero Sign intent. No spend key is passed to native wallet2.

Before signed import and again immediately before actual publication, the online
side rechecks chain output indices, real output keys/commitments/unlock data, all
ring members and spent/pending state. Refresh precedes reloading the protected
prepared context. The original signed bytes are verified with Eventuality,
Bulletproof+, CLSAG, key-image/ring positions and commitment conservation, and
published unchanged. A fresh normal-priority fee quote must still fit the approved fee; a higher current quote rejects the old payment instead of changing it. Raw signed transaction bytes must round-trip identically through the parser, so a noncanonical wire alias is never silently reserialized for publication. Import/recovery alone never broadcasts.

## CLI contract

Every request is `{action:"monero_cross_pc",root,vault_id,command:{step:...}}` via
`--manual`, `--usb`, `--memory-manual` or `--memory-usb`. No passphrase is a command
field. `secret_required` prompts accept `{password:"..."}`. The ordinary PC
password prompt uses `field:"password"`; begin/join additionally use
`field:"exchange_password",new_exchange:true/false`. The latter flag comes from
the trusted child command, never imported file captions. Financial commands keep
the existing phone → PC password sequence.

| Step | Command fields | Result |
| --- | --- | --- |
| `list` | none | usable view status, public sessions, limits |
| `eligible_outputs` | `endpoint` | scan status; mature RingCT output ID/amount/height/image-known summaries |
| `initialize_view` | none | own view initialized; phone approval when absent; no network |
| `begin` | none | public `descriptor`; online role |
| `join` | `descriptor` | offline role; refuses an existing session ID |
| `export_outputs` | `endpoint,session_id,output_ids?` | encrypted `packet`; empty IDs means all, never silent truncation |
| `images` | `packet` | encrypted proof `packet`; privacy phone approval; no network |
| `import_images` | `endpoint,packet` | verified image count; current node checks |
| `prepare` | `endpoint,session_id,recipient,amount` | encrypted `packet`, typed `plan`, core `summary` |
| `review_payment` | `packet` | core `summary`, typed `plan`, session/digest; no stage change, phone, financial key or network |
| `sign` | `packet` | encrypted signed `packet`, typed `plan`, core `summary`; Sign phone approval; no network |
| `import_signed` | `endpoint,packet` | exact validated `signed`, core `summary`, `broadcast:false` |
| `recover_signed` | `endpoint,session_id` | same exact `signed` after fresh checks; no new signature/broadcast |
| `last` | `session_id` | exact previously committed ciphertext |
| `abort` | `session_id` | cleared private session, durable tombstone |

Every successful command also returns `session_summary` with the verified current
public sessions and view state, avoiding another password prompt to render the
next stage. An unrelated corrupt session cannot suppress an already committed
reply: a fixed `session_summary_error` accompanies the actual result instead.
Stored sessions with a plan also carry a core-derived `summary`, including the typed payment `expires_unix` (distinct from the descriptor's session expiry). UI payment
reviews must use these summaries, not deserialize economic captions from a file.

Online states: `online_export_outputs`, `online_import_images`, `online_prepare`,
`online_import_signed`, `online_ready_to_broadcast`. Offline states:
`offline_import_outputs`, `offline_import_payment`, `offline_signature_exported`.
`expired` and `aborted` sessions are inactive. In-flight sessions are deliberately
not part of a portable full financial backup; new-PC restore requires a new
exchange, not a replay of a previous profile's DPAPI session blob.

The Images `manual_required` event includes trusted `exchange` with
`exchange_session`, `encrypted_request_hash`, `output_count`. Sign includes
`transfer_summary`, `exchange_session_id`, `encrypted_request_hash`. These hashes
come from the typed Envelope serialization, **not** the raw file byte SHA.
The compact phone preview adds derived asset fields and a full typed approval
hash; older phones reject its appended purpose7. The phone must explicitly name
key-image / spend-linkage disclosure and state that it is not payment approval.

## Current bounds and validation

- Maximum encrypted file: 1,800,000 bytes; plaintext: 1,250,000 bytes. Witness bytes
  are charged cumulatively while RPC chunks/blocks are collected, not after an
  unbounded allocation. An oversized real block/batch fails with a precise error.
- Up to 64 output claims per session; up to 16 selected inputs per payment;
  current RingCT / v15–v16 consensus only. Witness blocks containing legacy V1
  non-miner transactions are currently rejected. Pre-RingCT own outputs and
  additional non-miner timelocks are unsupported.
- Positive amount/fee, 0.01 XMR fee safety cap, at most 15-minute payment window;
  expired signed results require a new prepare/sign operation, never alteration
  of the old approval. System wall-clock correctness is required for expiry.
- Own default and explicitly registered subaddresses are independently scanned.
- No physical Windows/Android pair or physical air gap is established by the
  Linux valueless test. The implemented WPF/Android workflow and package hashes
  require separate native qualification. Physical-device validation remains
  external; no independent third-party security certification is claimed.

Developer verification: `cargo test -p wv-core --features monero-pc,tpm-short
cross_pc --lib`; `cargo check --workspace --all-targets`; strict targeted clippy.
Build the disposable CLI/example with `--features regtest`, then run
`scripts/test-monero-cross-pc.py --resources <reviewed-local-test-tools>`. The
script starts only offline fakechain daemons on dynamically chosen loopback
ports and deletes its disposable wallets/chain. It uses separate profile/phone
emulators, actual hardened CLI children, stock wallet2 funding/proof import and
payment verification, denied network syscalls in offline branches, exact recovery,
RAM checkpoint acknowledgement and rejected-save rollback.

The optional private native-phone fixture test writes only to an explicitly
provided absent path via `WALLETVAULT_SYNTHETIC_XMR_EXCHANGE_FIXTURE`; its Unix file
mode is0600. It contains synthetic phone state/request/PIN and MAC-invalid count/
hash variants, never a production financial private key. Never add it to Git.

Primary source: pinned official Monero wallet2 v0.18.5.4,
`src/wallet/wallet2.cpp::export_key_images/import_key_images` and
`src/crypto/crypto.cpp::generate_ring_signature/check_ring_signature` at
`85f036ba7019cd36f08e8a38a27c37ea7b522618`; pinned monero-wallet0.2.0 scanner and
monero-oxide0.1.0 transaction/ring-signature parser. The official wallet2 upstream
and native view-only helper are unchanged by this protocol.
