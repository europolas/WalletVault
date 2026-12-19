# Windows 0.4.35-dev

[P384 source](https://github.com/europolas/WalletVault/tree/win-v0.4.35-dev) · [Package sizes and SHA-256 digests](qa-release.json)

The Windows minimum-window audit covered 17 layout issues and three state or messaging issues. Wizard titles, session controls and the Profile storage actions stay accessible while the body scrolls. Payment review and completion open at the relevant step. The saved recipient name shares the label row. Forms use the standard gaps, action sizes and card radius.

The backup wizard shows the SFTP step only for destinations that use a server. The sending wallet chooser distinguishes the crypto balance from its fiat value and shows when the selected balance was checked. Paused Monero scans now show resume instructions.

The Windows VPS checks use isolated synthetic data, both themes, and 100%, 125%, 150%, 175% and 200% window DPI. These tests do not transfer funds or test a physical phone.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.49-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.
