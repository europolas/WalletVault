param(
    [string]$Output = 'artifacts\windows-x64',
    [switch]$PublicRelease,
    [string]$CertificateThumbprint='',
    [string]$TimestampServer='',
    [string]$SignToolPath='',
    [ValidateSet('CurrentUser','LocalMachine')][string]$CertificateStore='CurrentUser'
)
$ErrorActionPreference='Stop'
if($PublicRelease -and ($CertificateThumbprint.Replace(' ','') -notmatch '^[0-9a-fA-F]{40}$' -or $TimestampServer -notmatch '^https://' -or !(Test-Path -LiteralPath $SignToolPath -PathType Leaf))){throw 'Public release requires an explicit publisher certificate thumbprint, HTTPS timestamp server and trusted Windows SDK signtool.exe path.'}
if(!$PublicRelease -and ($CertificateThumbprint -or $TimestampServer -or $SignToolPath)){throw 'Signing parameters require explicit -PublicRelease.'}
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
Set-Location (Split-Path $PSScriptRoot -Parent)
$RuntimeOutput=Join-Path $Output 'app'
New-Item -ItemType Directory -Path $RuntimeOutput -Force|Out-Null
$env:PATH="$env:USERPROFILE\.cargo\bin;"+$env:PATH
# Windows PowerShell 5.1 treats native stderr as error records: inspect exit codes explicitly.
$ErrorActionPreference='Continue'
cargo test --locked --workspace
if($LASTEXITCODE -ne 0){throw 'Core tests failed'}
$previousEncodedFlags=$env:CARGO_ENCODED_RUSTFLAGS
$separator=[string][char]31
$flags=if($previousEncodedFlags){$previousEncodedFlags -split $separator}else{$env:RUSTFLAGS -split ' ' | Where-Object {$_}}
$cargoHome=if($env:CARGO_HOME){$env:CARGO_HOME}else{Join-Path $env:USERPROFILE '.cargo'}
$env:CARGO_ENCODED_RUSTFLAGS=(@($flags | Where-Object {$_}) + @(
    "--remap-path-prefix=$(Join-Path $cargoHome 'registry')=/_cargo/registry",
    "--remap-path-prefix=$((Get-Location).Path)=/_walletvault"
)) -join $separator
try {
    cargo build --locked --release -p walletvault-cli -p walletvault-launcher --features tpm-short
    if($LASTEXITCODE -ne 0){throw 'Core build failed'}
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS=$previousEncodedFlags
}
$ErrorActionPreference='Stop'
# Stage and verify the pinned upstream daemon before adding a publisher signature.
& (Join-Path $PSScriptRoot 'build-monero-daemon.ps1') -Output $RuntimeOutput -LicenseOutput (Join-Path $Output 'licenses\monerod-official')
$signing=@{CertificateThumbprint=$CertificateThumbprint;TimestampServer=$TimestampServer;SignToolPath=$SignToolPath;CertificateStore=$CertificateStore}
if($PublicRelease){& (Join-Path $PSScriptRoot 'sign-windows-package.ps1') -Directory $RuntimeOutput @signing -DaemonOnly}
$daemonHash=(Get-FileHash -LiteralPath (Join-Path $RuntimeOutput 'monerod.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
$ErrorActionPreference='Continue'
dotnet restore apps/windows/WalletVault.Windows.csproj -r win-x64 --locked-mode
if($LASTEXITCODE -ne 0){throw 'Locked Windows dependencies do not match'}
dotnet publish apps/windows/WalletVault.Windows.csproj --no-restore -c Release -r win-x64 --self-contained true -o $RuntimeOutput "-p:WalletVaultMoneroDaemonSha256=$daemonHash"
if($LASTEXITCODE -ne 0){throw 'Windows client build failed'}
$ErrorActionPreference='Stop'
Copy-Item target\release\walletvault-cli.exe (Join-Path $RuntimeOutput walletvault-cli.exe) -Force
& (Join-Path $PSScriptRoot 'build-tpm-helper.ps1') -Output $RuntimeOutput
& (Join-Path $PSScriptRoot 'build-monero-helper.ps1') -Output $RuntimeOutput
Copy-Item target\release\walletvault-launcher.exe (Join-Path $Output WalletVault.exe) -Force
# Development symbols are not required to run the portable release.
Get-ChildItem $RuntimeOutput -Filter *.pdb -File -Recurse|Remove-Item
Write-Output "Windows application: $Output\WalletVault.exe"

Copy-Item THIRD_PARTY_NOTICES.txt (Join-Path $Output THIRD_PARTY_NOTICES.txt) -Force
$LicenseOutput = Join-Path $Output licenses
New-Item -ItemType Directory -Path $LicenseOutput -Force | Out-Null
Copy-Item licenses\* $LicenseOutput -Recurse -Force
if($PublicRelease){
    & (Join-Path $PSScriptRoot 'sign-windows-package.ps1') -Directory $Output @signing
    if((Get-FileHash -LiteralPath (Join-Path $RuntimeOutput 'monerod.exe') -Algorithm SHA256).Hash.ToLowerInvariant() -ne $daemonHash){throw 'Signed daemon changed after its exact hash was compiled into the Windows client.'}
}else{Write-Output 'Development package: Authenticode production verification has not been performed.'}
