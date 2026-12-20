# Windows 0.4.41-dev

[P392 source](https://github.com/europolas/WalletVault/tree/win-v0.4.41-dev) · [Package sizes and SHA-256 digests](qa-release.json)

Choose **Resume** on the Monero balance page to continue from the last saved block. Windows reads older scan caches and writes a more compact representation inside the protected watch file at the next save. Keep using this version or later once a compact checkpoint has been saved. Older builds cannot read the compact format. The profile still has a 32 MiB aggregate limit. A full profile now reports a storage limit instead of a memory error.

**Create full backup** opens the destination form without a separate remote profile upload for readiness. Export and restore now accommodate large Monero watch files and provider settings within the archive limits. **Open Backups** in Activity takes you directly to Backups. Tests used synthetic profiles, including a large checkpoint and an archive over 32 MiB. They did not access a personal profile or a live customer SFTP server.

**Add recipient** offers the same 14 network and asset combinations as **Create key**. Long wallet selections stay on one line. The Wallets toolbar and import page say **Add key**. Key creation and address verification place the password field next to the action. Settings cards, backup buttons and Monero receiving addresses use consistent spacing. The phone PIN change page sets initial keyboard focus for Escape.

Android screens no longer have a shared footer. Response sent ends with Done. File errors and save results appear near the heading, and the approval timer stays with the code.

Android [0.3.53-dev source](https://github.com/europolas/WalletVault/tree/android-v0.3.53-dev) and [package checks](android.json) cover the companion build. Android UI checks use simulated devices with synthetic data.

The Windows VPS checks use isolated synthetic data, both themes, and 100%, 125%, 150%, 175% and 200% window DPI. These tests do not transfer funds or test a physical phone.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.53-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.
