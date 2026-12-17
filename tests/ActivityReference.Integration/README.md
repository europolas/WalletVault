# Native activity reference regressions

This console harness links the production `ActivityReferences`, `ActivityHub`,
`RemoteProfileCrypto` and `ProfileSaveState` sources. The private MainWindow shell
and SFTP transport surface are isolated doubles. It uses real Windows
`ProtectedData`/CurrentUser DPAPI and atomic files; it opens no real profile,
window, clipboard, network connection or financial operation.

Build on Windows with the .NET 10 Windows Desktop SDK. Run both phases as the
same logged-in Windows account in **separate processes**:

```powershell
dotnet publish tests/ActivityReference.Integration -c Release -r win-x64 --self-contained true -o reference-tests
.\reference-tests\ActivityReference.Integration.exe --write C:\Tests\qa0343-activity-example
.\reference-tests\ActivityReference.Integration.exe --read C:\Tests\qa0343-activity-example
```

The destination must be new, and its name must start with `qa0343-activity-`.
The second process requires the harness's synthetic marker. Reports contain
assertion names, counts and booleans only. Reference markers are synthetic;
tests ensure they never enter plain activity metadata, journals or exports.

Coverage includes same-profile restart, separate-profile reference/status
isolation with a shared safe journal, RAM clearing and load/save suppression on
lock, storage epoch/session changes, DPAPI/JSON errors, null records, factory
validation and the 500-entry / 1 MiB read / 900 KiB write limits.

These checks exercise the real persistence adapter with a boolean lock shell.
They do not replace native WPF verification of `LockSftp`, panel text/tooltips,
accessibility names, search clearing and disabled context actions. The SFTP
transport double does not prove a real server commit. DPAPI CurrentUser is
account-bound, not a promise to resist an administrator copying blobs between
profiles in the same account; no security model is changed by this harness.
