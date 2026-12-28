# WalletVault 0.4.46-dev and Phone 0.3.55-dev

[Windows source](https://github.com/europolas/WalletVault/tree/win-v0.4.46-dev) · [Android source](https://github.com/europolas/WalletVault/tree/android-v0.3.55-dev) · [Downloads and hashes](qa-release.json)

## P397 · Pair a phone using QR

1. On the offline phone, tap **Scan QR code** once. Keep the camera pointed at the Windows QR card. Windows advances every three seconds and repeats the sequence.
2. **QR 5 of 11** identifies the part on the PC. **Scanned 7 of 11** counts distinct parts received by the phone. Starting midway is fine. If a part is missed, wait for the next cycle or use **Pause** and step with **Previous** or **Next**.
3. **Play** resumes from the current part. **Restart** plays from the beginning of the same request. The session countdown continues while paused. Click the magnifier or the QR to enlarge it. Return to the instructions to open the response.
4. The phone advances automatically once it has every part. Approve on the phone and copy its encrypted `.wvresponse` file to the PC. Choose **Open response file** and compare every group on both devices. Only confirm if they match. An expired session needs a new request.
5. The same QR controls are available for the multipart recovery test. Single-code approvals and USB pairing keep their separate workflows.

## Test coverage

The package check covered 948 Windows files and 93 Android tests. Windows UI checks use synthetic requests. The scanner tests check repeated and missing parts, navigating back, the PIN transition and multiple font sizes.

Extract the full Windows ZIP to a new folder. Install the separate ARM64 APK on a compatible test phone. The APK keeps the previous development signer. Both packages are development builds. Use a disposable profile without funds. Physical camera capture, real phone security hardware and a production TPM pairing were outside these automated checks.
