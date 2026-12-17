# Windows 0.4.34-dev

[P383 source](https://github.com/europolas/WalletVault/tree/win-v0.4.34-dev) · [Package sizes and SHA-256 digests](qa-release.json)

The tagged Windows build scripts now use matching, checksum-verified Unbound 1.26.2 and OpenSSL 3.6.5 libraries for Monero. This avoids link errors when the MSYS2 system libraries move to OpenSSL 4.

Long addresses, labels and action text in the details panels can wrap at larger Windows text sizes. The Address book checks cover selecting a recipient after filtering, editing, confirming and cancelling deletion, plus reaching the controls at up to 225% text size.

This update includes the [previous release](../0.4.32-dev/README.md). Wallets, Address book, Transactions and Unlock use the same corner radius as the Send Crypto cards. The recipient list shows each name above the network and address. The selected address uses the primary text color. Save and Cancel stay inside the Edit recipient card.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.49-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.

The desktop layout was checked with synthetic data under Wine at 100%, 125%, 150%, 175% and 200% display scaling, including selection, cancellation and both themes. This does not cover physical TPM, Android or live payment testing.
