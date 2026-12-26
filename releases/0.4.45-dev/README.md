# WalletVault 0.4.45-dev and Phone 0.3.54-dev

[P396 source](https://github.com/europolas/WalletVault/tree/win-v0.4.45-dev) · [Android source](https://github.com/europolas/WalletVault/tree/android-v0.3.54-dev) · [Downloads and SHA-256](qa-release.json)

## Address Protection

- Open **Security → Address protection → Settings** to opt in. New profiles start with monitoring off. Existing profiles keep the saved choice. **Wallets → Send Crypto** still works without a registry.
- Inspect signing evidence, history coverage and linked addresses. A limited search cannot prove an address is safe. Additional history checks can disclose public addresses to a provider.
- Test recovery before allocating reserve addresses. The independent registry and recovery verifier require separate operator setup. Read the [registry guide in Lithuanian](../../docs/76-address-registry.md) before testing. The desktop ZIP does not run a trusted registry for you.
- Review a protected Bitcoin change address, separate Vault and Spending roles, or review a proposed transfer. Each payment needs approval. Check the registry before resuming an interrupted transfer. Never retry a broadcast with an unknown outcome just because a provider is slow.
- The offline Android companion shows the reserve batch and recovery details and checks supported payment requests. Update both apps together.

## Scope

This is a development build. Extract the entire ZIP into a new folder. Install the separate ARM64 APK on a compatible test phone. The Android package keeps the prior development certificate. The Windows ZIP has no production publisher signature.

The packaging checks covered 948 Windows files and 92 Android unit tests. Use only disposable test profiles. Synthetic tests do not establish physical TPM compatibility, camera and USB interoperability on your phone, production registry independence or real settlement. There has been no independent security audit.
