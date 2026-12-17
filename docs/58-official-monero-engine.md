# Official Monero view-only synchronization

WalletVault 0.3.29 uses the unmodified official Monero `wallet2` engine from
[v0.18.5.4](https://github.com/monero-project/monero/tree/85f036ba7019cd36f08e8a38a27c37ea7b522618),
commit `85f036ba7019cd36f08e8a38a27c37ea7b522618`.
`WalletVault-Monero.exe` is our private-pipe adapter linked to that engine,
not an official upstream executable or a remote wallet service.

The production scanning path has no Rust/SDK scanner fallback. Official
`wallet2::refresh` fetches and recognizes blocks using the configured monerod's
standard RPC. Official encrypted cache serialization, balance/unlocked balance,
key-image import and spent rescanning maintain the view-only wallet. Windows TLS
uses the official engine's system-root certificate handling. HTTPS is required
except literal local-node HTTP. The daemon must be synchronized mainnet.

The native process receives the private view key and public account address,
never a spend key. It asserts watch-only mode and a null spend key before daemon
initialization. There is no listening wallet-RPC server. Its only result channel
is a private child-process pipe; diagnostic stdout/stderr are discarded and file
logging is disabled. UI progress is separately constructed from public counters,
never forwarded from private cache/output JSON. The existing phone-approved
financial signing adapter is retained, with an authenticated output bridge; that
adapter no longer downloads or scans blocks for balance discovery.

## Saved state and incremental refresh

Encrypted native keys/cache buffers are part of the protected Monero view state.
Local profiles use current-user DPAPI. SFTP profiles use the existing RAM profile
filesystem, encrypted remote snapshot and optional explicitly selected local
backup. `wallet2` is generated/loaded with an empty wallet filename and memory
buffers; it creates no native wallet, keys, cache, ring database or log file.
The adapter acknowledges a checkpoint only after the parent saves it successfully.
During a full initial scan, the adapter bounds the cached hash prefix using the
official wallet2 blockchain export/import methods. It discards a prefix only
after an actually scanned hash matches a checkpoint compiled into the pinned
official Monero source. The checkpoint and subsequent history remain available;
no transaction scan, transfer record or restore height is skipped. This avoids
retaining millions of old hashes until the latest compiled checkpoint is reached.
No server-supplied or freshly invented trust anchor is accepted in production.
Oversized state fails before overwriting the last readable protected checkpoint.

Stop or a failed node preserves the last completed checkpoint; an interrupted
batch may be fetched again. Reorganization handling belongs to official wallet2.
The bridge replaces output state from the resulting authoritative native cache.

Later refreshes load that cache and scan only what the official engine determines
is missing. A newly initialized watch state still needs an initial scan from its
explicit restore height. Header synchronization can precede transaction scanning.
An incomplete scan, failed connection or missing spent-status approval never
becomes a displayed zero. No automatic restore-height advancement skips history.
Do not compare an initial full history scan with Cake Wallet's cached refresh.

Known local key images are imported into the official view-only wallet. New
outputs need the existing phone-approved local spend operation to calculate
images; the native process still never receives the spend key. Raw images in this
private trusted local bridge are not an API for accepting unauthenticated images
from strangers. Pre-RingCT outputs can be recognized, but the current financial
signer explicitly rejects spending them instead of constructing an invalid spend.

## Build and package

Install normal official Monero build dependencies. Linux:

```sh
./scripts/build-monero-helper.sh
```

Windows uses MSYS2 UCRT64. In its build shell, install:

```sh
pacman -S --needed git make mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-cmake mingw-w64-ucrt-x86_64-ninja mingw-w64-ucrt-x86_64-boost mingw-w64-ucrt-x86_64-openssl mingw-w64-ucrt-x86_64-zeromq mingw-w64-ucrt-x86_64-libsodium mingw-w64-ucrt-x86_64-hidapi mingw-w64-ucrt-x86_64-unbound
```

Then in PowerShell from the repo:

```powershell
./scripts/build-monero-helper.ps1 -MsysRoot C:\msys64 -Output artifacts\windows-x64
```

The scripts verify the exact upstream Git commit, clean tracked source and pinned
submodules, then inject the separate adapter at CMake configuration without
changing upstream files. The Windows script copies recursive UCRT native DLL
imports beside the helper, rejecting an MSYS runtime dependency. Keep the complete
package together. Licenses and source/submodule pins are in
`licenses/monero-official`; native runtime notices and build package versions are
in `licenses/monero-native`. No raw mainnet blockchain download is bundled.

`WalletVault-Monero-Test` is a separate excluded-by-default target for a disposable
loopback fakechain. Only that test executable accepts the synthetic hardfork
schedule and synthetic history checkpoints for testing the same cache operations. It must never be shipped. Production rejects a missing/mismatched helper.

## Validation scope

See the release research report for measured runs and exact results. Checks use
public blocks and valueless synthetic wallets, not user keys or funds. They cover
checkpoint resume, RAM-only storage, received/spent/change/subaddress balances,
phone-emulated image calculation/signing, daemon rejection of a corrupted spend,
and full backup/recovery. These tests do not constitute an independent audit or
prove that an infected operating system cannot read process memory.

[Official wallet RPC](https://docs.getmonero.org/rpc-library/wallet-rpc/)
describes refresh/cache/balance semantics; `get_balance` is not an arbitrary
address balance service. [Official daemon RPC](https://docs.getmonero.org/rpc-library/monerod-rpc/)
provides public chain data. The [blockchain import guide](https://www.getmonero.org/resources/user-guides/importing_blockchain.html)
is for local node databases; importing a raw chain does not replace wallet scanning.
