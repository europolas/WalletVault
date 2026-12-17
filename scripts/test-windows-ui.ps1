param([string]$AppDirectory = 'artifacts\windows-x64',[string]$FixturePath='')
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path $AppDirectory).Path
$exe = Join-Path $directory 'WalletVault.exe'
$payload=if(Test-Path (Join-Path $directory 'app\WalletVault.exe')){Join-Path $directory 'app'}else{$directory}
if (!(Test-Path $exe)) { throw 'Publish the standalone Windows application first.' }
if(!$FixturePath){$FixturePath=Join-Path (Split-Path $PSScriptRoot -Parent) 'apps\windows\UiFixture.json'}
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
if(!(Test-Path -LiteralPath $fixture -PathType Leaf)){throw 'Supply the external synthetic UI fixture; it is not shipped in the user package.'}
# Run from an interactive desktop, not a service/session 0. All vaults are synthetic temporary files.
Remove-Item (Join-Path $payload 'ui-test-appearance.json') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $payload 'ui-wpf-report.json') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $payload 'ui-wpf-error.txt') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $payload 'ui-wpf-storage-error.txt') -ErrorAction SilentlyContinue
Get-ChildItem $payload -File -Filter 'ui-wpf-*.png' | Remove-Item
Remove-Item (Join-Path $payload 'ui-wpf-reference-geometry.json') -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $exe -ArgumentList @('--ui-smoke-test','--ui-fixture',('"'+$fixture+'"')) -WorkingDirectory $directory -PassThru
# Full regression includes native captures, CRUD and real public USB fixtures.
# This harness timeout is separate from every product authorization deadline.
if (!$process.WaitForExit(600000)) { $process.Kill(); throw 'UI check timed out.' }
$errorFile = Join-Path $payload 'ui-wpf-error.txt'
if (Test-Path $errorFile) { throw (Get-Content $errorFile -Raw) }
$reportFile = Join-Path $payload 'ui-wpf-report.json'
if ($process.ExitCode -ne 0 -or !(Test-Path $reportFile)) { throw 'UI check failed or did not produce its report.' }
Get-Content $reportFile
