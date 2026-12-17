param([string]$Output='artifacts\windows-x64\app',[string]$LicenseOutput='artifacts\windows-x64\licenses\monerod-official')
$ErrorActionPreference='Stop'
$archiveHash='1ccac3b476ba75bf6dfdfa848f6520a79b64cdf3457a160eaa0dad82d5a2a042'
$binaryHash='08a63d368e6443ac4359434d3d816f2b9663fa457c7e2bc158684e4d34e8f2a5'
$temporary=Join-Path ([IO.Path]::GetTempPath()) ('WalletVault-monerod-build-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $temporary|Out-Null
try{
    $archive=Join-Path $temporary 'official.zip'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://downloads.getmonero.org/cli/monero-win-x64-v0.18.5.4.zip' -OutFile $archive
    if((Get-FileHash $archive).Hash.ToLowerInvariant() -ne $archiveHash){throw 'Official Monero archive digest mismatch'}
    Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $temporary 'extracted')
    $daemon=@(Get-ChildItem (Join-Path $temporary 'extracted') -Filter monerod.exe -File -Recurse)
    if($daemon.Count -ne 1 -or (Get-FileHash $daemon[0].FullName).Hash.ToLowerInvariant() -ne $binaryHash){throw 'Official daemon digest mismatch'}
    New-Item -ItemType Directory $Output,$LicenseOutput -Force|Out-Null
    Copy-Item -LiteralPath $daemon[0].FullName -Destination (Join-Path $Output 'monerod.exe') -Force
    Copy-Item (Join-Path (Split-Path $PSScriptRoot -Parent) 'licenses\monerod-official\*') $LicenseOutput -Force
    'Verified official monerod v0.18.5.4 staged; this script does not start or synchronize it.'
}finally{Remove-Item -LiteralPath $temporary -Recurse -Force}
