# WalletVault 0.4.46-dev and Phone 0.3.60-dev

[Windows source](https://github.com/europolas/WalletVault/tree/win-v0.4.46-dev) · [Android source](https://github.com/europolas/WalletVault/tree/android-v0.3.60-dev) · [Downloads and hashes](qa-release.json)

## P401–P402 · Phone update and Kotlin checks

Install the ARM64 APK over Phone 0.3.58-dev. The package ID and development certificate match the previous build. Windows 0.4.46-dev stays unchanged. Open Settings on the phone and check for **v0.3.60-dev · Released 2027-01-01**.

This update replaces the 0.3.59-dev test candidate, which was withheld after inconsistent keyboard tests. The app waits for layout and window focus before requesting the keyboard. Leaving the form or dismissing an open keyboard cancels the pending request.

The phone draws the dark background behind the system bars and accounts for display cutouts. On the payment screen, check that the keyboard opens with the PIN field focused and that both the field and **Proceed** stay visible. The accessibility status on the WalletVault heading announces operation updates without copying input values. The status clears when the operation finishes or the screen changes.

GitHub Actions treats Kotlin warnings as errors for debug, validation, release, unit tests and device tests. It checks system bar icons, accessibility state and PIN visibility with a software keyboard.

## P398–P400 · Android checks

The Android build targets Android 17 (API 37) and still supports Android 11 and later. The QR progress counter, response timer, and both recovery confirmations now use Android string resources. The settings icon retains its original geometry. A failed settings write must prevent a successful reset receipt.

GitHub Actions requires debug, validation and release Lint reports. Warnings fail the build. The only rule excluded is `ChromeOsAbiSupport` because WalletVault Phone ships an ARM64 native library for phones. The workflow checks free space before installation. It runs one emulator at a time and removes its data and system image before downloading the next one. It waits for the user profile and package service to be ready and copies each APK before installation. GitHub runs the same APK on Android 11, 14, 15, 16 and 17. The emulator test covers Settings, Back, the response timer, recovery checkboxes, QR progress and Address Protection.

## P397 · Pair a phone using QR

1. On the offline phone, tap **Scan QR code** once. Keep the camera pointed at the Windows QR card. Windows advances every three seconds and repeats the sequence.
2. **QR 5 of 11** identifies the part on the PC. **Scanned 7 of 11** counts distinct parts received by the phone. Starting midway is fine. If a part is missed, wait for the next cycle or use **Pause** and step with **Previous** or **Next**.
3. **Play** resumes from the current part. **Restart** plays from the beginning of the same request. The session countdown continues while paused. Click the magnifier or the QR to enlarge it. Return to the instructions to open the response.
4. The phone advances automatically once it has every part. Approve on the phone and copy its encrypted `.wvresponse` file to the PC. Choose **Open response file** and compare every group on both devices. Only confirm if they match. An expired session needs a new request.
5. The same QR controls are available for the multipart recovery test. Single-code approvals and USB pairing keep their separate workflows.

## Test coverage

The package check covered 948 Windows files and 97 Android tests. Windows UI checks use synthetic requests. The scanner tests check repeated and missing parts, navigating back, the PIN transition and multiple font sizes.

Extract the full Windows ZIP to a new folder. Install the separate ARM64 APK on a compatible test phone. The APK keeps the previous development signer. Both packages are development builds. Use a disposable profile without funds. Physical camera capture, real phone security hardware and a production TPM pairing were outside these automated checks.
