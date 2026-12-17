param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$Output,
    [ValidateSet('Light','Dark')][string]$Theme = 'Light',
    [int]$AttachProcessId,
    [ValidateSet(0,96,120,144,168)][int]$ExpectedDpi = 0,
    [switch]$DisconnectedSession
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DonationProbeInput {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr key, IntPtr flags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint key, uint mapType);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    public static bool PressKey(IntPtr window, byte key) {
        if (GetForegroundWindow() != window) return false;
        byte scan = (byte)MapVirtualKey(key, 0);
        keybd_event(key, scan, 0, UIntPtr.Zero);
        keybd_event(key, scan, 2, UIntPtr.Zero);
        return true;
    }
}
'@

function FindId($parent, [string]$id) {
    $filter = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $filter)
}

function WaitFor([scriptblock]$probe, [int]$seconds = 12) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $item = & $probe
        if ($null -ne $item) { return $item }
        Start-Sleep -Milliseconds 120
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw ('Could not verify: ' + $probe)
}

function InvokeElement($element) {
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function ReadView($parent, $walker, [int]$depth = 0) {
    if ($depth -gt 12) { throw 'Unexpected Donate automation nesting' }
    for ($child = $walker.GetFirstChild($parent); $child; $child = $walker.GetNextSibling($child)) {
        $child
        ReadView $child $walker ($depth + 1)
    }
}

function Key([int]$code) {
    if (!$DisconnectedSession) {
        if (![DonationProbeInput]::PressKey($handle, [byte]$code)) {
            throw 'WalletVault lost the foreground. Give WalletVault focus and run the test again.'
        }
        return
    }
    if (![DonationProbeInput]::PostMessage($handle, 0x0100, [IntPtr]$code, [IntPtr]1) -or
        ![DonationProbeInput]::PostMessage($handle, 0x0101, [IntPtr]$code, [IntPtr]1)) {
        throw 'Could not post keyboard input'
    }
}

function OpenDonate {
    InvokeElement $link
    WaitFor { FindId $main 'WalletVaultDonationDialog' }
}

function ConfirmDismissed {
    $null = WaitFor { if (!(FindId $main 'WalletVaultDonationDialog') -and $link.Current.IsEnabled) { $true } }
}

function WaitFocus([string]$previous = '', [string]$expected = '') {
    WaitFor {
        if ($DisconnectedSession) {
            foreach ($id in $required) {
                $element = FindId $dialog $id
                if ($element.Current.HasKeyboardFocus -and $id -ne $previous -and
                    (!$expected -or $id -eq $expected)) { return $id }
            }
            return
        }
        $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
        if ($focus -and $focus.Current.ProcessId -eq $main.Current.ProcessId -and
            $focus.Current.HasKeyboardFocus -and $focus.Current.AutomationId -like '*Donation*' -and
            $focus.Current.AutomationId -ne $previous -and
            (!$expected -or $focus.Current.AutomationId -eq $expected)) { $focus.Current.AutomationId }
    } 4
}

$app = $null
$childProcess = $null
$report = $null
try {
    Remove-Item -LiteralPath $Output, ($Output + '.error') -ErrorAction SilentlyContinue
    if ($AttachProcessId) {
        $childProcess = Get-Process -Id $AttachProcessId
    } else {
        $arguments = @('--ui-smoke-test', '--ui-fixture', ('"' + (Join-Path $Root 'UiFixture.json') + '"'), '--ui-qa-donate')
        if ($Theme -eq 'Dark') { $arguments += '--ui-qa-donate-dark' }
        $app = Start-Process -FilePath (Join-Path $Root 'WalletVault.exe') -ArgumentList $arguments -WorkingDirectory $Root -PassThru
        $childProcess = WaitFor {
            $childInfo = Get-CimInstance Win32_Process -Filter ('ParentProcessId=' + $app.Id) |
                Where-Object Name -eq 'WalletVault.exe' | Select-Object -First 1
            if ($childInfo) { Get-Process -Id $childInfo.ProcessId -ErrorAction SilentlyContinue }
        }
    }
    $handle = WaitFor {
        $childProcess.Refresh()
        if ($childProcess.MainWindowHandle -ne 0) { $childProcess.MainWindowHandle }
    }
    $main = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    $link = WaitFor { FindId $main 'OpenDonationDialog' }
    [DonationProbeInput]::SetForegroundWindow($handle) | Out-Null
    if (!$DisconnectedSession) {
        $null = WaitFor { if ([DonationProbeInput]::GetForegroundWindow() -eq $handle) { $true } } 4
    }
    $dialog = OpenDonate
    $required = @('DonationHeading', 'DonationSubtitle', 'DonationQr', 'DonationAddressLabel', 'DonationAddress',
        'CopyDonationAddress', 'CloseDonationDialog', 'DismissDonationDialog')
    $report = [ordered]@{
        theme = $Theme
        dpi = [DonationProbeInput]::GetDpiForWindow($handle)
        bounds = @($dialog.Current.BoundingRectangle.Width, $dialog.Current.BoundingRectangle.Height)
        openedViaAbout = $true
        status = 'Running'
        focusSource = if ($DisconnectedSession) { 'Provider HasKeyboardFocus (disconnected desktop)' } else { 'Desktop FocusedElement' }
        views = [ordered]@{}
    }
    if ($ExpectedDpi -and $report.dpi -ne $ExpectedDpi) {
        throw "Expected $ExpectedDpi DPI, measured $($report.dpi)."
    }
    foreach ($view in @('Raw','Control','Content')) {
        $walker = switch ($view) {
            Raw { [System.Windows.Automation.TreeWalker]::RawViewWalker }
            Control { [System.Windows.Automation.TreeWalker]::ControlViewWalker }
            Content { [System.Windows.Automation.TreeWalker]::ContentViewWalker }
        }
        $nodes = @(ReadView $dialog $walker)
        $ids = @($nodes | ForEach-Object { $_.Current.AutomationId })
        $missing = @($required | Where-Object { $_ -notin $ids })
        $report.views[$view] = @{count = $nodes.Count; missing = $missing}
        $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Output
        if ($missing) { throw "Missing in ${view}: $($missing -join ', ')" }
    }
    $address = FindId $dialog 'DonationAddress'
    $value = $address.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current
    if (!$value.IsReadOnly -or !$value.Value.StartsWith('bc1')) { throw 'Expected a read-only Bitcoin address' }
    foreach ($id in ('DonationHeading','DonationSubtitle','DonationQr','DonationAddressLabel')) {
        if ([string]::IsNullOrWhiteSpace((FindId $dialog $id).Current.Name)) { throw "Missing accessible name for $id" }
    }
    if ($DisconnectedSession) {
        $report.providerFocusedElements = @()
        foreach ($id in ('CopyDonationAddress','CloseDonationDialog')) {
            (FindId $dialog $id).SetFocus()
            $report.providerFocusedElements += WaitFocus '' $id
        }
    } else {
        $report.initialFocusedElement = WaitFocus '' 'CloseDonationDialog'
        $report.tabFocusedElements = @()
        $tabOrder = @('DismissDonationDialog','DonationAddress','CopyDonationAddress','CloseDonationDialog')
        foreach ($expected in $tabOrder) {
            Key 9
            $report.tabFocusedElements += WaitFocus '' $expected
        }
    }
    $copy = FindId $dialog 'CopyDonationAddress'
    InvokeElement $copy
    $null = WaitFor { if ($copy.Current.Name -like '*Copied') { $true } }
    $report.copyInvoked = $true
    InvokeElement (FindId $dialog 'CloseDonationDialog')
    ConfirmDismissed
    $report.closeInvoked = $true
    $dialog = OpenDonate
    InvokeElement (FindId $dialog 'DismissDonationDialog')
    ConfirmDismissed
    $report.captionCloseInvoked = $true
    $dialog = OpenDonate
    Key 27
    ConfirmDismissed
    $report.escapeDismissed = $true
    if (!$DisconnectedSession) {
        $report.focusOnDismiss = WaitFor {
            $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
            if ($focus.Current.ProcessId -eq $main.Current.ProcessId -and
                $focus.Current.HasKeyboardFocus -and $focus.Current.AutomationId -eq 'OpenDonationDialog') {
                $focus.Current.AutomationId
            }
        } 4
    }
    $report.status = 'Passed'
    $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Output
} catch {
    if ($report) {
        $report.status = 'Failed'
        if (!$DisconnectedSession) {
            $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
            if ($focus) {
                $report.focusOnFailure = @{
                    id = $focus.Current.AutomationId
                    hasKeyboardFocus = $focus.Current.HasKeyboardFocus
                    inWalletVault = ($focus.Current.ProcessId -eq $main.Current.ProcessId)
                }
            }
        }
        $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Output
    }
    ($_.ToString() + ' ' + $_.ScriptStackTrace) | Set-Content -LiteralPath ($Output + '.error')
    exit 1
} finally {
    if ($app) {
        if ($childProcess) { Stop-Process -Id $childProcess.Id -ErrorAction SilentlyContinue }
        Stop-Process -Id $app.Id -ErrorAction SilentlyContinue
    }
}
