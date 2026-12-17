param(
    [string]$InputDirectory = 'artifacts\windows-x64',
    [Parameter(Mandatory=$true)][string]$Destination,
    [Parameter(Mandatory=$true)][string]$SourceCommit,
    [switch]$PublicRelease,
    [string]$CertificateThumbprint
)
$ErrorActionPreference='Stop'
$officialDaemonHash='08a63d368e6443ac4359434d3d816f2b9663fa457c7e2bc158684e4d34e8f2a5'
$publisher=([string]$CertificateThumbprint).Replace(' ','').ToUpperInvariant()
if($PublicRelease -and $publisher -notmatch '^[0-9A-F]{40}$'){throw 'Public packaging requires the explicitly selected publisher certificate thumbprint.'}
if(!$PublicRelease -and $publisher){throw 'A publisher thumbprint requires explicit PublicRelease mode.'}
function Read-CompiledDaemonPin([string]$assembly){
    $temporary=Join-Path ([IO.Path]::GetTempPath()) ('WalletVault-package-metadata-'+[Guid]::NewGuid().ToString('N'))
    try{
        New-Item -ItemType Directory -Path $temporary|Out-Null
        $dotnet=(Get-Command dotnet -ErrorAction Stop).Source
        $project=Join-Path $PSScriptRoot 'ReadPackageMetadata\ReadPackageMetadata.csproj'
        $ErrorActionPreference='Continue'
        & $dotnet build $project -c Release --nologo -v quiet -o $temporary "-p:BaseIntermediateOutputPath=$temporary\obj\" '-p:RestoreIgnoreFailedSources=true' *> (Join-Path $temporary 'build.log')
        if($LASTEXITCODE -ne 0){throw 'The metadata-only package inspector could not be built.'}
        $ErrorActionPreference='Stop'
        $json=& $dotnet (Join-Path $temporary 'ReadPackageMetadata.dll') $assembly
        if($LASTEXITCODE -ne 0){throw 'Compiled daemon metadata could not be verified.'}
        $metadata=$json|ConvertFrom-Json
        $pins=@($metadata.pins)
        if($metadata.sha256 -notmatch '^[0-9a-fA-F]{64}$'){throw 'Invalid inspected assembly digest.'}
        if($pins.Count -gt 1 -or ($pins.Count -eq 1 -and ($pins[0] -isnot [string] -or $pins[0] -notmatch '^[0-9A-Fa-f]{64}$'))){throw 'Compiled daemon metadata is ambiguous or invalid.'}
        return @{count=$pins.Count;value=if($pins.Count){$pins[0].ToLowerInvariant()}else{$null};assembly_sha256=$metadata.sha256}
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Recurse -Force}}
}
function Test-PackagePe([string]$path){
    $stream=[IO.File]::OpenRead($path)
    try{
        if($stream.Length -lt 64 -or $stream.ReadByte() -ne 77 -or $stream.ReadByte() -ne 90){return $false}
        $stream.Position=60;$bytes=New-Object byte[] 4
        if($stream.Read($bytes,0,4) -ne 4){throw 'Invalid PE header.'}
        $offset=[BitConverter]::ToUInt32($bytes,0)
        if($offset -gt $stream.Length-4){throw 'Invalid PE header offset.'}
        $stream.Position=$offset
        return $stream.Read($bytes,0,4) -eq 4 -and [BitConverter]::ToUInt32($bytes,0) -eq 17744
    }finally{$stream.Dispose()}
}
function Assert-PublisherReport([string]$root,[string]$expected){
    $path=Join-Path $root 'windows-signature-verification.json'
    if(!(Test-Path -LiteralPath $path) -or (Get-Item -LiteralPath $path).Length -gt 2MB){throw 'A bounded verified publisher report is required.'}
    $report=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
    if($report.schema -ne 1 -or $report.certificate_thumbprint -ne $expected){throw 'Signing report does not match the selected publisher.'}
    $entries=@{};foreach($entry in $report.files){
        $name=([string]$entry.file).Replace('\','/');$relative=$name.Replace('/',[IO.Path]::DirectorySeparatorChar)
        $full=[IO.Path]::GetFullPath((Join-Path $root $relative))
        if(!$name -or [IO.Path]::IsPathRooted($name) -or !$full.StartsWith($root+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or $entries.ContainsKey($name)){throw 'Signing report contains an invalid or duplicate path.'}
        if($entry.status -ne 'Valid' -or $entry.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or $entry.signer -notmatch '^[0-9a-fA-F]{40}$'){throw 'Signing report contains an unverified PE entry.'}
        $entries[$name]=$entry
    }
    $owned=@('WalletVault.exe','WalletVault.dll','walletvault-cli.exe','WalletVault-TpmHelper.exe','WalletVault-Monero.exe','monerod.exe')
    $count=0
    foreach($file in Get-ChildItem -LiteralPath $root -File -Recurse){
        $isPe=Test-PackagePe $file.FullName
        if(!$isPe){if($owned -contains $file.Name){throw 'An owned runtime file is not a valid PE.'};continue}
        $name=$file.FullName.Substring($root.Length+1).Replace('\','/')
        if(!$entries.ContainsKey($name)){throw 'A package PE is absent from the verified signing report.'}
        $entry=$entries[$name];$signature=Get-AuthenticodeSignature -LiteralPath $file.FullName
        if($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $entry.signer -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $entry.sha256){throw 'Package PE signature or report digest mismatch.'}
        if($owned -contains $file.Name -and ($signature.SignerCertificate.Thumbprint -ne $expected -or !$signature.TimeStamperCertificate)){throw 'Owned package PE has the wrong publisher or no timestamp.'}
        $count++
    }
    if(!$count -or $count -ne $entries.Count){throw 'Signing report and current package PE set differ.'}
    return $report
}
function Write-RetainedPublisherReport([string]$destination,[object]$verified){
    $retained=@(foreach($entry in $verified.files){
        $relative=([string]$entry.file).Replace('/',[IO.Path]::DirectorySeparatorChar)
        $full=[IO.Path]::GetFullPath((Join-Path $destination $relative))
        if(!$full.StartsWith($destination+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Retained signing entry escaped the package.'}
        if(Test-Path -LiteralPath $full -PathType Leaf){[ordered]@{file=$entry.file;sha256=$entry.sha256;signer=$entry.signer;status=$entry.status}}
    })
    if(!$retained.Count){throw 'No verified publisher entries remain in the package.'}
    [ordered]@{schema=$verified.schema;certificate_thumbprint=$verified.certificate_thumbprint;files=$retained}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $destination 'windows-signature-verification.json') -Encoding UTF8
}
$inputPath=(Resolve-Path $InputDirectory).Path
$destinationPath=[IO.Path]::GetFullPath($Destination)
if(Test-Path $destinationPath){throw 'Package destination must be new; refusing to overwrite existing files.'}
$payload=Join-Path $inputPath 'app'
foreach($name in @('WalletVault.exe','WalletVault.dll','walletvault-cli.exe','WalletVault-TpmHelper.exe','WalletVault-Monero.exe','monerod.exe','coreclr.dll')){
    if(!(Test-Path (Join-Path $payload $name))){throw "Missing runtime payload: $name"}
}
$daemonHash=(Get-FileHash -LiteralPath (Join-Path $payload 'monerod.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
if($daemonHash -ne $officialDaemonHash -and !$PublicRelease){throw 'A changed daemon requires explicit verified PublicRelease packaging; the development raw pin is not overridden.'}
$pin=Read-CompiledDaemonPin (Join-Path $payload 'WalletVault.dll')
if($pin.count -and $pin.value -ne $daemonHash){throw 'Bundled daemon does not match the exact compiled WPF pin.'}
if($PublicRelease){
    if($pin.count -ne 1){throw 'PublicRelease requires one exact compiled daemon pin.'}
    $verifiedReport=Assert-PublisherReport $inputPath $publisher
}elseif($daemonHash -ne $officialDaemonHash){throw 'Official development daemon digest mismatch'}
if(!(Test-Path (Join-Path $inputPath 'WalletVault.exe'))){throw 'Missing native launcher'}
$cultures=@('cs','de','es','fr','it','ja','ko','pl','pt-BR','ru','tr','zh-Hans','zh-Hant')
$removedBytes=0L;$removedFiles=0
New-Item -ItemType Directory $destinationPath|Out-Null
foreach($file in Get-ChildItem $inputPath -File -Recurse){
    $relative=$file.FullName.Substring($inputPath.Length+1)
    # A repackaged input can contain its old manifest. Never hash that file
    # into the new manifest and then overwrite it with different bytes.
    if($relative -eq 'PACKAGE-MANIFEST.json'){continue}
    $parts=$relative.Split('\')
    # These folders contain only audited framework satellite resources. Refuse
    # to hide unexpected files under a culture name.
    if($parts.Length -ge 3 -and $parts[0] -eq 'app' -and $cultures -contains $parts[1]){
        if($file.Name -notlike '*.resources.dll'){throw "Unexpected culture payload: $relative"}
        $removedBytes+=$file.Length;$removedFiles++;continue
    }
    if($file.Extension -eq '.pdb' -or $file.Name -match '^ui-|fixture|\.test\.' -or $file.Name -eq 'WalletVault-Monero-Test.exe'){continue}
    $target=Join-Path $destinationPath $relative
    New-Item -ItemType Directory (Split-Path $target) -Force|Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $target
}
if((Get-FileHash -LiteralPath (Join-Path $destinationPath 'app\monerod.exe') -Algorithm SHA256).Hash.ToLowerInvariant() -ne $daemonHash -or (Get-FileHash -LiteralPath (Join-Path $destinationPath 'app\WalletVault.dll') -Algorithm SHA256).Hash.ToLowerInvariant() -ne $pin.assembly_sha256){throw 'Daemon or inspected client changed while packaging.'}
if($PublicRelease){Write-RetainedPublisherReport $destinationPath $verifiedReport;Assert-PublisherReport $destinationPath $publisher|Out-Null}
if(@(Get-ChildItem $destinationPath -File -Filter '*.dll').Count){throw 'Root must not contain DLL files'}
$version=(Get-Item (Join-Path $payload 'WalletVault.dll')).VersionInfo.ProductVersion.Split('+')[0]
$androidBuild=Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\apps\android\app\build.gradle.kts') -Raw
$phoneMatch=[regex]::Match($androidBuild, 'versionName\s*=\s*"(?<version>\d+\.\d+\.\d+-dev)"')
if(!$phoneMatch.Success){throw 'Compatible Android version is missing from the release source.'}
$compatiblePhone=$phoneMatch.Groups['version'].Value
$readmePath=Join-Path $destinationPath 'README.txt'
$readme=if(Test-Path -LiteralPath $readmePath){[IO.File]::ReadAllText($readmePath)}else{
    "Extract the full archive and start WalletVault.exe. Keep app/ and licenses/ beside it. See Help for setup and recovery."
}
$heading="WalletVault Windows $version / compatible Phone $compatiblePhone"
if($readme -match '^WalletVault Windows [^\r\n]+'){
    $readme=[regex]::Replace($readme,'^WalletVault Windows [^\r\n]+',$heading)
}else{
    $readme=$heading+"`r`n`r`n"+$readme
}
[IO.File]::WriteAllText($readmePath,$readme)
$files=@(Get-ChildItem $destinationPath -File -Recurse|ForEach-Object{
    @{name=$_.FullName.Substring($destinationPath.Length+1).Replace('\','/');bytes=$_.Length;sha256=(Get-FileHash $_.FullName).Hash.ToLowerInvariant()}
})
$manifest=@{version=$version;compatible_phone=$compatiblePhone;source_commit=$SourceCommit;layout='native-launcher-app-directory';monero_engine='official-wallet2';monero_default='bundled-local-pruned-direct-p2p';monerod_version='v0.18.5.4';monerod_sha256=$daemonHash;official_monerod_unsigned_sha256=$officialDaemonHash;signing_mode=if($PublicRelease){'publisher-verified'}else{'development'};publisher_thumbprint=if($PublicRelease){$publisher}else{$null};monero_upstream='v0.18.5.4';monero_commit='85f036ba7019cd36f08e8a38a27c37ea7b522618';excluded_satellite_files=$removedFiles;excluded_satellite_bytes=$removedBytes;files=$files}
[IO.File]::WriteAllText((Join-Path $destinationPath 'PACKAGE-MANIFEST.json'),($manifest|ConvertTo-Json -Depth 5))
$manifest
