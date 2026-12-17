# Native Windows TPM helper

Experimental WalletVault sealed-key adapter. Product: `cmd/wv-tpm-helper`.
One bounded JSON operation on private inherited pipes; financial private keys are
never accepted. Windows TBS + Microsoft Platform Crypto Provider only. No
software/TCP/environment fallback. Bundled Go compiler output needs no installed
Go runtime. Build via `scripts/build-tpm-helper.ps1`; toolchain hashes in
`TOOLCHAIN.json`, dependencies in `go.mod` / `go.sum`.

The CNG parent belongs to the current Windows user/profile namespace. Never clear
the TPM or delete arbitrary CNG keys to repair it. `preflight` creates, correctly
opens and deletes only a new synthetic parent and submits no wrong authorization.

`--cleanup-check` creates/deletes only its own fresh synthetic parent.
`--qualify` additionally submits ONE intentionally wrong authorization only if
its DA safety checks pass; that uses a GLOBAL TPM dictionary-attack attempt.
It is an explicit developer check, never app startup. It reads but never changes
global settings. Results do not attest physical chip origin.

`cmd/wv-tpm-lab` requires the explicit `tpmtest` build tag and an owned loopback
simulator; it is excluded from product builds. Its private synthetic broker
traffic must not be logged. See docs/36-tpm-native-apps-and-recovery.md.
