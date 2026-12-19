# Windows 0.4.39-dev

[P388 source](https://github.com/europolas/WalletVault/tree/win-v0.4.39-dev) · [Package sizes and SHA-256 digests](qa-release.json)

Update both applications to change the connection method for a paired phone. The phone shows the requested pairing type, including on profiles with no wallets. Windows checks the phone reply and the PC password before saving the setting. The request contains no wallet record and cannot authorize a wallet operation.

For QR, scan once, confirm the WalletVault PIN on the phone and enter three groups of four characters in Windows. For USB, select the device in Windows and click Start. The button stays disabled without a selection. The encrypted reply returns automatically when the phone is connected.

On Android, use Proceed below the PIN or the keyboard checkmark. The PIN fields and buttons use 12 dp spacing. Secondary actions share an outline. Payment approval shows the app logo and fills the available height. Open Verify full address and details to review the Solana blockhash refresh policy. The USB waiting screen offers two matching buttons to open a file manually or stop the process.

Android [0.3.50-dev source](https://github.com/europolas/WalletVault/tree/android-v0.3.50-dev) and [package checks](android.json) cover the companion build. The Android UI tests use a simulated device and synthetic profile.

The Windows VPS checks use isolated synthetic data, both themes, and 100%, 125%, 150%, 175% and 200% window DPI. These tests do not transfer funds or test a physical phone.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.50-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.
