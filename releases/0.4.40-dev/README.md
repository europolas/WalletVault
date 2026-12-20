# Windows 0.4.40-dev

[P389 source](https://github.com/europolas/WalletVault/tree/win-v0.4.40-dev) · [Package sizes and SHA-256 digests](qa-release.json)

Windows keeps completed Monero scans at 100%, lets you retry cancelled approvals and labels incomplete payment checks. The recovery phrase screen explains session expiry. PC password forms use the same UTF-8 byte limit. Long selections, security rows, wizard titles and key creation fields adapt to larger text.

Android keeps the QR action visible on its card and resumes pairing after screen lock setup within the original time limit. Cancelling manual USB selection returns to the start screen. Payment and recovery dialogs share the app style. On short screens the PIN form scrolls to the action when the keyboard opens. Scroll up or dismiss the keyboard to review payment details.

The P390 phone update uses 20 dp insets on all four sides of each card. Settings shows the version and release date below Reset application. The scanner shows a framed preview without diagnostics or a footer. Back closes the scanner or stops USB setup. The Windows ZIP is unchanged.

P391 removes the shared footer from Android screens. Response sent ends with Done. File errors and save results appear near the heading, and the approval timer stays with the code.

Android [0.3.53-dev source](https://github.com/europolas/WalletVault/tree/android-v0.3.53-dev) and [package checks](android.json) cover the companion build. Android UI checks use simulated devices with synthetic data.

The Windows VPS checks use isolated synthetic data, both themes, and 100%, 125%, 150%, 175% and 200% window DPI. These tests do not transfer funds or test a physical phone.

This is a development build without a production publisher signature. Extract the entire ZIP into a new directory. The Android companion remains a separate 0.3.53-dev download.

The Windows package uses a self-contained .NET 10 WPF build, the Rust Windows GNU target and a Windows x64 Go TPM helper. The pinned Monero binaries and their native libraries carry over from the previous verified package. The package manifest lists the individual file hashes. Windows CI builds the native helper separately from pinned upstream source.
