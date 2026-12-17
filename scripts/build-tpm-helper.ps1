param([string]$Output = 'artifacts\windows-x64')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sourceCommit = & git -C $root rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0 -or $sourceCommit -cnotmatch '^[0-9a-f]{40}$') { throw 'TPM helper requires a Git checkout' }
function Assert-CleanSource {
    $status = @(& git -C $root status --porcelain --untracked-files=normal)
    if ($LASTEXITCODE -ne 0 -or $status.Count -ne 0 -or (& git -C $root rev-parse HEAD) -cne $sourceCommit) {
        throw 'TPM helper requires the original clean source commit'
    }
}
Assert-CleanSource
$spec = Get-Content (Join-Path $root 'apps\tpm-helper\TOOLCHAIN.json') -Raw | ConvertFrom-Json
$releaseVersion = (Get-Content (Join-Path $root 'apps\tpm-helper\release-version.txt') -Raw).Trim()
if ($releaseVersion -cnotmatch '^\d+\.\d+\.\d+-dev$') { throw 'Invalid TPM helper release version' }
$archive = $spec.archives | Where-Object { $_.os -eq 'windows' -and $_.arch -eq 'amd64' }
$toolDirectory = Join-Path $root ('local\go-' + $spec.version)
$go = Join-Path $toolDirectory 'go\bin\go.exe'
if (!(Test-Path $go)) {
    New-Item -ItemType Directory -Path $toolDirectory -Force | Out-Null
    $zip = Join-Path $toolDirectory $archive.filename
    Invoke-WebRequest -UseBasicParsing -Uri ('https://go.dev/dl/' + $archive.filename) -OutFile $zip
    if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant() -ne $archive.sha256) { throw 'Go toolchain checksum mismatch' }
    Expand-Archive -LiteralPath $zip -DestinationPath $toolDirectory -Force
}
if ((& $go version) -notmatch [regex]::Escape($spec.version)) { throw 'Unexpected Go compiler version' }
$destination = [IO.Path]::GetFullPath((Join-Path $root $Output))
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Push-Location (Join-Path $root 'apps\tpm-helper')
$oldTarget = $env:GOOS; $oldArch = $env:GOARCH; $oldCGO = $env:CGO_ENABLED
$oldErrorAction = $ErrorActionPreference
try {
    # Windows PowerShell 5.1 maps normal Go download progress on stderr to
    # NativeCommandError; only the native exit code decides success.
    $ErrorActionPreference = 'Continue'
    $env:GOOS = 'windows'; $env:GOARCH = 'amd64'; $env:CGO_ENABLED = '0'
    & $go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'TPM dependency verification failed' }
    & $go test -mod=readonly ./...
    if ($LASTEXITCODE -ne 0) { throw 'TPM helper tests failed' }
    & $go vet -mod=readonly ./...
    if ($LASTEXITCODE -ne 0) { throw 'TPM helper analysis failed' }
    Assert-CleanSource
    & $go build -buildvcs=true -mod=readonly -trimpath "-ldflags=-s -w -buildid=walletvault-tpm-$releaseVersion" -o (Join-Path $destination 'WalletVault-TpmHelper.exe') ./cmd/wv-tpm-helper
    if ($LASTEXITCODE -ne 0) { throw 'TPM helper build failed' }
    $buildInfo = (& $go version -m (Join-Path $destination 'WalletVault-TpmHelper.exe')) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $buildInfo -notmatch "(?m)\bvcs\.revision=$sourceCommit\r?$" -or
        $buildInfo -notmatch '(?m)\bvcs\.modified=false\r?$') {
        Remove-Item -LiteralPath (Join-Path $destination 'WalletVault-TpmHelper.exe') -Force
        throw 'TPM helper has unexpected Git build information'
    }

} finally {
    $ErrorActionPreference = $oldErrorAction
    $env:GOOS = $oldTarget; $env:GOARCH = $oldArch; $env:CGO_ENABLED = $oldCGO
    Pop-Location
}
