# WalletVault

WalletVault is a self-custody wallet for **Windows 11 x64**. You can create or import keys, check balances, verify receiving addresses and sign payments on your PC. Choose a local second factor or require approval from a paired, offline Android phone. An optional SFTP server stores an encrypted working profile.

[Website and product tour](https://walletvault.dev/) · [Get started](#get-started) · [Recovery](#backups-and-recovery) · [Cryptography](#cryptography-and-trust-boundaries) · [Build](#build-from-source) · [Contribute](#contributing) · [GPL-3.0-only](LICENSE)

> [!WARNING]
> **Development build for testing.** WalletVault has not undergone an independent security audit. It can broadcast real transactions. Use a disposable profile and empty wallets while evaluating it. Keep existing keys and backups independent of WalletVault. Never put real secrets in a bug report, an AI prompt or a test fixture.

![WalletVault on Windows showing the wallet list with example balances](https://walletvault.dev/wave-0446/assets/screens/light-wallets.png)

## Current downloads

Windows now lets you pause, resume, step through and enlarge the pairing QR sequence. Open the scanner once on the phone. It counts distinct parts and opens the pairing screen when all parts have arrived. Install both updates to use the full set of controls.

| Package | Requirements | Download | Bytes |
| --- | --- | --- | ---: |
| Windows **0.4.46-dev** | Windows 11 x64, TPM 2.0 | [Portable ZIP](https://walletvault.dev/chatgpt/downloads/WalletVault-Windows-x64-0.4.46-dev.zip) · [SHA-256](https://walletvault.dev/chatgpt/downloads/WalletVault-Windows-x64-0.4.46-dev.zip.sha256) | 98,113,275 |
| Phone **0.3.57-dev** | Android 11 or later, ARM64 | [Separate APK](https://walletvault.dev/chatgpt/downloads/WalletVault-Phone-arm64-0.3.57-dev.apk) · [SHA-256](https://walletvault.dev/chatgpt/downloads/WalletVault-Phone-arm64-0.3.57-dev.apk.sha256) | 10,357,317 |

The ZIP includes the Windows runtime. The phone app is a separate download for Maximum protection. The [release manifest](releases/0.4.46-dev/qa-release.json) records the source commit, URL, size and digest of each file. The two packages have independent release histories. See the [Windows changes and test scope](releases/0.4.46-dev/README.md).

**Address Protection is optional.** Choose **Security → Address protection → Settings** to enable it. Ordinary sending works with monitoring off. Reserve allocation and verified change need an [independent registry and recovery verifier](docs/76-address-registry.md). A visibility check cannot certify an address as safe.

### Check the downloads

Run the applicable command in PowerShell from the download directory.

```powershell
Get-FileHash .\WalletVault-Windows-x64-0.4.46-dev.zip -Algorithm SHA256
Get-FileHash .\WalletVault-Phone-arm64-0.3.57-dev.apk -Algorithm SHA256
```

| File | Expected SHA-256 |
| --- | --- |
| ZIP | `680bca44abf8844628f1965154abb73301a87796e9fd96b452023bb6dca3ba46` |
| APK | `3b5ac5b095375691d2ee8b1e3f7040fa97e6c8daf2712bdb7d6445dd9da183fa` |

Compare all 64 characters, ignoring case. Stop if anything differs. A matching hash checks file integrity against that reference. A compromised download site could replace both the file and its checksum. These QA packages have no production signing assurance.

## Get started

1. Extract the entire ZIP into a **new folder**. Keep `app/` and `licenses/` beside the top-level `WalletVault.exe`. Launch that executable. Keep the previous installation and a tested backup when trying an update.
2. **Returning users** can connect an existing SFTP profile or restore a full backup from the setup screen. For a new profile, select a protection mode and set a unique PC password.
3. Enroll the required factor. Save the recovery material offline, separately from the PC and the backup. For Maximum, install the verified APK on the dedicated phone, connect over USB with file transfer enabled and compare the pairing details on both screens.
4. Open **Wallets → Create key** to start with a new empty wallet. Use **Add keys** for imports. Check the asset, network and full receiving address before sharing it. Use **Verify all** to review addresses.
5. Open **Backups**, export a full recovery archive and test recovery in an isolated setup. Repeat after adding keys or changing protection. See **Starter guide** and **Help** in the app for guided steps.

### Choose a protection mode

| | Standard | Maximum |
| --- | --- | --- |
| Required on the PC | PC password and TPM 2.0 | PC password and TPM 2.0 |
| Approval | Authenticator code (TOTP) or a supported FIDO2 credential, including compatible security keys or Windows Hello | A paired offline Android device with its own PIN and Android authentication |
| Phone connection | WalletVault Phone is optional | USB file transfer for setup. Choose USB files or QR for supported daily approvals |
| Full restore | Archive, PC password used at export and an unused recovery code valid for that backup | Archive, PC password used at export, 24 WalletVault recovery words and their original PIN |

**USB files** exchanges encrypted requests and replies using phone storage or manual file transfer. **QR** displays a single request to scan and accepts a 12-character phone response in three groups of four. Check the request on the phone before approving. Use the current session only. A wrong, correctly formatted response can consume a TPM attempt.

An offline phone approves an operation. Windows still handles the unlocked signing key. Malware on the signing PC could observe secrets or change payment details. Standard also relies on Windows for local factor checks. Lock the application when you step away.

## Wallets and payments

| Network | Supported assets |
| --- | --- |
| Bitcoin | BTC |
| Ethereum | ETH, USDC, USDT |
| Solana | SOL, USDC, USDT |
| Monero | XMR |
| TRON | TRX, USDT |
| Base | ETH, USDC |
| Arbitrum | ETH, USDC |

- **Receive and send.** Verify the full address on the intended network. In **Send Crypto**, select a recipient or paste an address, enter the amount and review fees and the estimated amount received. Check the native asset available for fees. Tokens with the same symbol on different networks can have different contracts.
- **Track activity.** Transactions, wallet balances and approximate fiat values depend on the configured services. Check transaction status before retrying an interrupted broadcast. RPC providers can observe requests, timing, client IPs and queried addresses.
- **Sign on a separate PC.** Under **Settings → Offline payment files**, the online PC prepares a request, a disconnected PC with a Local profile reviews and signs it, and the online PC imports the reply for broadcast. Supported workflows include Bitcoin, EVM networks, TRON and Solana with durable nonces. Check both PCs and keep the exchange passphrase separate from transferred files.
- **Monero.** The [Monero engine](docs/58-official-monero-engine.md) uses upstream wallet code and a node for synchronization. Allow time and disk space for the initial sync. **Monero offline exchange** has its own [cross-PC protocol](docs/monero-cross-pc-protocol.md) for session files, wallet synchronization and key images.

## Backups and recovery

**Local** keeps the working profile on this PC and supports disconnected operation after setup. **SFTP** keeps an encrypted working profile on a server you control. Verify the SSH host key through a trusted channel before saving it. You need server access to save changes. See the [SFTP setup guide](docs/45-sftp-server-guide.md).

A server revision can disappear with the server. Keep an independent full archive on separate media. A structure check detects some file damage. Only a successful test restore demonstrates that you have the right credentials and recovery material.

1. Preserve the original archive. On the destination PC, choose **Restore from backup** and select a copy. Check the archive and enter the PC password that applied when it was made.
2. Follow the prompts for the protection mode recorded in the archive. For Maximum, enter the recovery words and their original PIN **only on the phone**. This phrase belongs to WalletVault recovery. It cannot independently recreate your wallet keys in another wallet.
3. Finish enrollment on the destination TPM, verify the restored public addresses against independent records and make a fresh backup. Keep the old copy until you have verified the new one.

## Cryptography and trust boundaries

The following describes the implementation in this source tree. Each layer has a specific job. Review the linked code before changing a format or relying on a security property.

| Layer | Implementation |
| --- | --- |
| PC password | A password-derived key wraps a random vault secret. The [Argon2id profile](crates/wv-core/src/crypto.rs) uses version 19, 65,536 KiB of memory, three passes, four lanes, a 16-byte salt and a 32-byte result. See [master credential handling](crates/wv-core/src/master.rs). |
| Wallet records | [XChaCha20-Poly1305](crates/wv-core/src/crypto.rs) provides authenticated encryption with 24-byte nonces. Record layers use distinct key material and bind context such as identifiers and revisions as associated data. Public metadata can remain visible. |
| Hardware protection | A separate random per-record key is protected through the [TPM helper](apps/tpm-helper) and [TPM authorization flow](crates/wv-core/src/tpm_short.rs). The short response authorizes an operation. It is never the stored record key. See also [Standard mode](crates/wv-core/src/pc_only.rs). |
| Phone exchange | [Return-channel protection](crates/wv-core/src/usb_return.rs) uses X-Wing, combining X25519 and ML-KEM-768, for supported encrypted replies. Authenticated encryption ties replies to their request. The Android app uses Android Keystore and AES-GCM for device-bound protection. Its [manifest](apps/android/app/src/main/AndroidManifest.xml) requests no Internet permission. |
| Remote storage | The [Windows storage layer](apps/windows/RemoteProfileCrypto.cs) uses client-side AES-GCM with purpose-specific keys derived using HMAC-SHA-256. SSH protects transport. The server can still observe activity, deny service or delete files. |
| Recovery | [Full backup](crates/wv-core/src/full_backup.rs) and [Standard backup](crates/wv-core/src/pc_only/backup.rs) implement recovery separately from normal access on the original TPM. Protect the archive against offline guessing with a strong, unique password. |

These controls cannot guarantee a trustworthy operating system, random number generator, display or build. Process memory, crash dumps and paging can expose secrets. A hybrid exchange mechanism alone gives no system-wide guarantee about future attacks.

## Build from source

Use a fresh Git clone for each platform. Run commands from the repository root unless a different shell is specified. The first build needs Internet access for dependencies. The Windows build reads the Git commit and rejects uncommitted changes, including untracked files. A downloaded source ZIP lacks that Git metadata.

```sh
git clone https://github.com/europolas/WalletVault.git
cd WalletVault
git status --short
```

The commands below build your checkout. The release manifest identifies the original Windows and Android source commits. In a clone with the original release history, use `git switch --detach win-v0.4.46-dev` or `git switch --detach android-v0.3.57-dev` in the respective checkout to inspect those versions. Local builds have their own signing identity and may differ byte for byte from the downloads.

### Windows desktop

Install Git for Windows, PowerShell, Visual Studio 2022 Build Tools with **Desktop development with C++** and a Windows SDK, Rust via rustup with the x64 MSVC toolchain, and [.NET SDK 10.0.402](global.json). Use a short path without apostrophes. Install MSYS2 at `C:\msys64` for the native Monero helper.

In an **MSYS2 UCRT64** shell, install the native dependencies.

```bash
pacman -S --needed git make curl tar zstd \
  mingw-w64-ucrt-x86_64-{gcc,cmake,ninja,boost,openssl,zeromq,libsodium,hidapi,unbound}
```

In **PowerShell** from the clean checkout, build and run the portable desktop app.

```powershell
rustup toolchain install 1.99.1-x86_64-pc-windows-msvc --profile minimal --component rustfmt --component clippy
dotnet --version
.\scripts\build-windows.ps1 -Output artifacts\windows-x64
.\artifacts\windows-x64\WalletVault.exe
```

[The build script](scripts/build-windows.ps1) runs Rust tests, builds the launcher and CLI, stages the hash-checked Monero daemon and publishes the self-contained WPF application. The [TPM helper build](scripts/build-tpm-helper.ps1) fetches and checks the pinned Go toolchain. The [Monero helper build](scripts/build-monero-helper.ps1) clones Monero v0.18.5.4 with submodules and verifies the pinned commit. It [verifies and extracts](scripts/monero-deps.sh) Boost 1.92, OpenSSL 3.6.5 and the matching Unbound 1.26.2 library under `local/monero-deps` without replacing system libraries. Leave time for the native build.

If the clean-source check fails, inspect `git status --short` and commit your intended changes locally or use another clone. Keep the Git check and dependency verification enabled. A development build does not require the publisher's signing credentials.

### Android companion

Use Linux x86-64 with Git, Python 3, a native C/C++ toolchain, rustup, JDK 17 and the Android SDK command-line tools. Set `ANDROID_HOME` to your SDK directory and accept the required SDK licenses. Use a dedicated checkout because the build regenerates Kotlin bindings and copies native libraries and notices.

```bash
rustup toolchain install 1.99.1 --profile minimal
rustup target add aarch64-linux-android
"$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager" \
  "platforms;android-37.0" "build-tools;37.0.0" "ndk;27.2.12479018" "platform-tools"
export ANDROID_NDK_HOME="$ANDROID_HOME/ndk/27.2.12479018"
python3 scripts/build-android.py
apps/android/gradlew -p apps/android --no-daemon --max-workers=1 :app:lintValidation :app:lintRelease
python3 scripts/qa/check-android-lint.py
```

CI requires clean Android Lint reports for debug, validation and release. The single exception, `ChromeOsAbiSupport`, reflects the ARM64-only phone target. A matching x86_64 native bridge is not shipped.

[The Android script](scripts/build-android.py) builds the Rust bridge, generates UniFFI bindings, runs fixture tests, Gradle unit tests and lint, and checks the APK. To install the debug build on a **disposable ARM64 test phone** with USB debugging enabled, run the following command.

```bash
"$ANDROID_HOME/platform-tools/adb" install apps/android/app/build/outputs/apk/debug/app-debug.apk
```

Open WalletVault on the test phone. Do not remove a working installation or erase its data to bypass a signing mismatch. Removing it can destroy pairing material.

### Run checks

The [CI workflow](.github/workflows/ci.yml) records the platform jobs. For core development, use the [pinned Rust toolchain](rust-toolchain.toml) with rustfmt and Clippy.

```sh
python3 scripts/qa/check-tracked-artifacts.py
cargo fmt --all --check
cargo clippy --locked --workspace --all-targets --features wv-core/tpm-short-lab -- -D warnings
cargo test --locked --workspace --all-targets --features wv-core/tpm-short-lab
cargo test --locked --manifest-path vendor/monero-ed25519/Cargo.toml
cargo install cargo-audit --version 0.22.2 --locked
cargo audit
cargo audit --file vendor/monero-ed25519/Cargo.lock --no-fetch
```

Monero and Solana still need the v4 API of `curve25519-dalek`. Both lockfiles pin [the upstream change that makes AVX-512 opt-in](https://github.com/dalek-cryptography/curve25519-dalek/pull/695). Keep the stable Rust toolchain and leave the nightly AVX-512 backend disabled. See [RUSTSEC-2026-0620](https://rustsec.org/advisories/RUSTSEC-2026-0620.html).

Run the standalone Activity integration tests with `dotnet run --project tests/Activity.Integration`. The separate Windows-only `ActivityReference.Integration` harness still needs updates to its test host before it will compile.

After building Windows, run the UI check in an interactive test desktop.

```powershell
.\scripts\test-windows-ui.ps1 -AppDirectory .\artifacts\windows-x64 -FixturePath .\apps\windows\UiFixture.json
```

The lab feature exercises test scenarios. Hardware-backed approval, USB transfer, camera scanning, device authentication and recovery still require tests on real devices. Use synthetic data and separate profiles.

## How WalletVault is developed

WalletVault is developed with **OpenAI Codex**. The project maintainer sets the product requirements, chooses designs and makes release decisions. Codex helps explore the code, implement changes, write tests, investigate failures and prepare documentation. The repository records changes and release evidence so reviewers can compare the intended behavior with the implementation. AI assistance can miss defects. Security-sensitive changes need human review and independent testing.

| Directory | Where to start |
| --- | --- |
| [apps/windows](apps/windows) | C# and WPF desktop UI, profile storage and [in-app help](apps/windows/HelpTopics.json) |
| [apps/launcher](apps/launcher) and [apps/cli](apps/cli) | Portable launcher and Rust command-line backend |
| [crates/wv-core](crates/wv-core) | Wallet formats, authorization, recovery, address validation and signing |
| [crates/wv-platform](crates/wv-platform) | Platform integration |
| [apps/tpm-helper](apps/tpm-helper) and [apps/monero-helper](apps/monero-helper) | Go TPM operations and native Monero integration |
| [apps/android](apps/android) and [crates/wv-phone-bridge](crates/wv-phone-bridge) | Android companion and Rust bindings |
| [scripts](scripts) and [tests](tests) | Builds, test fixtures and QA tools |
| [releases](releases) | Versioned build records and checksums |

### Contributing

1. Start from the current source, make a focused change and explain the user-visible problem. Include platform and version information. Use English for public documentation and reports.
2. Add a regression test. For a storage or protocol change, explain compatibility with existing profiles, older backups and the separately versioned phone. Include negative cases such as a wrong factor, a replayed reply, corrupt data or an interrupted write.
3. Run the relevant checks above. For UI changes, include sanitized screenshots at the minimum window size and higher display scaling. State which hardware and workflows you actually tested.
4. Submit a pull request with the rationale, risks and results. Keep signing keys, real profiles, private endpoints, generated packages and machine-specific files out of Git. Disclose AI-assisted work so reviewers know what to check.

### Reporting security problems

Use [private vulnerability reporting](https://github.com/europolas/WalletVault/security/advisories/new) if the repository offers it. Otherwise arrange a private channel with the maintainer before sharing sensitive details. Avoid public exploit reports. Include affected versions, impact and minimal steps using synthetic data. Never send recovery material, wallet files, private keys, PINs, one-time codes, pairing requests or raw logs.

## License

WalletVault's original code is licensed under the **GNU General Public License, version 3 only** (SPDX `GPL-3.0-only`). See [LICENSE](LICENSE) for the full terms, including warranty limitations. If you distribute a modified build, preserve the notices, identify your changes and make the corresponding source available under the GPL as required by the license.

Third-party components retain their own licenses. Review [third-party notices](THIRD_PARTY_NOTICES.txt), the [license directory](licenses) and the notices in [vendored code](vendor) before redistributing a build.
