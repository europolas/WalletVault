# Native PriorityStrip integration check

Run on Windows with the pinned .NET 10 SDK and an immutable WalletVault `.43`
runtime. Keep this test's build/output directory outside the portable app.

```powershell
dotnet run --project tests/PriorityStrip.Integration/PriorityStrip.Integration.csproj -c Release -- C:\test\WalletVault\app C:\test\new-priority-result.json
```

The project links the current production `PriorityStripPanel.cs`. A small
reflection bridge uses the supplied runtime's real Fluent resources, vector
icons, UI strings and typography helpers. It does not instantiate `MainWindow`
or start the app, open a wallet/profile, touch clipboard, connect to networks,
or perform a financial operation. Theme initialization explicitly uses testing
mode and this console project's own directory. No foreground window is shown.

The 28 cases use seven component widths (1896, 1512, 1256, 1176, 1076, 976, 936 DIP)
and four text factors (1, 1.25, 1.5, 2), with all actionable alerts present,
`Activity` badge 500 and the `Ctrl+L` hint. Layout rounding and pixel snapping
match the app. The test waits for the WPF layout manager before reading actual
bounds; a synchronous first measure can still contain the prior wider label's
`DesiredSize` and is not a final-layout assertion.

A new JSON path is required. Exit 0 means every case fits, actionable/mandatory
segments remain visible, XMR percent and lock time remain whole, and the fixed
minimum `Failed` label remains untruncated. It records per-control estimates,
actual/native desired sizes, bounds, text constraints and the runtime DLL hash.
Exit 1 reports failed cases or an exception; exit 2 rejects invalid arguments.

This is a component/layout check, not full app qualification. It does not prove
keyboard focus, popup input, native capture protection, UI lock privacy,
High Contrast/Narrator or identity with approved full-window screenshots. Those
checks belong to the final unchanged runtime's native UI suite and visual review.
