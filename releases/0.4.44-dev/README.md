# Windows 0.4.44-dev

[P395 source](https://github.com/europolas/WalletVault/tree/win-v0.4.44-dev) · [Package sizes and SHA-256 digests](qa-release.json)

**Standard protection** daily limit fields now fit their columns, even at the minimum window width. Each column has a 12 DIP gap before its neighbor. The same layout applies to payment safeguards and switching to Standard protection.

This build includes the [0.4.43-dev changes](../0.4.43-dev/README.md). Choose **Resume** to continue a paused Monero scan. Older versions before 0.4.41-dev cannot read a checkpoint saved in the compact format. The SFTP working profile still has a 32 MiB limit.

Android [0.3.53-dev source](https://github.com/europolas/WalletVault/tree/android-v0.3.53-dev) and [package checks](android.json) cover the companion build. Android UI checks use simulated devices with synthetic data.

The Windows VPS checks use isolated synthetic data, both themes, and 100%, 125%, 150%, 175% and 200% window DPI. These tests do not transfer funds or test a physical phone.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.53-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.
