param(
    [Parameter(Mandatory=$true)][string]$Directory,
    [Parameter(Mandatory=$true)][string]$CertificateThumbprint,
    [Parameter(Mandatory=$true)][string]$TimestampServer,
    [Parameter(Mandatory=$true)][string]$SignToolPath,
    [ValidateSet('CurrentUser','LocalMachine')][string]$CertificateStore='CurrentUser',
    [switch]$DaemonOnly
)
$ErrorActionPreference='Stop'
$thumbprint=$CertificateThumbprint.Replace(' ','').ToUpperInvariant()
if($thumbprint -notmatch '^[0-9A-F]{40}$'){throw 'Select an explicit code-signing certificate thumbprint.'}
$timestampUri=$null
if(![Uri]::TryCreate($TimestampServer,[UriKind]::Absolute,[ref]$timestampUri) -or $timestampUri.Scheme -ne 'https' -or $timestampUri.UserInfo -ne ''){throw 'Provide an HTTPS RFC3161 timestamp server without credentials.'}
$tool=(Resolve-Path -LiteralPath $SignToolPath).Path
if([IO.Path]::GetFileName($tool) -ine 'signtool.exe' -or (Get-AuthenticodeSignature -LiteralPath $tool).Status -ne 'Valid'){throw 'Use a trusted Windows SDK signtool.exe.'}
$certificate=Get-Item -LiteralPath ('Cert:\'+$CertificateStore+'\My\'+$thumbprint) -ErrorAction Stop
if(!$certificate.HasPrivateKey -or $certificate.NotBefore -gt (Get-Date) -or $certificate.NotAfter -le (Get-Date)){throw 'The code-signing certificate is unavailable, expired, or has no private key.'}
if(!@($certificate.EnhancedKeyUsageList | Where-Object {$_.ObjectId -eq '1.3.6.1.5.5.7.3.3'}).Count){throw 'The selected certificate does not allow code signing.'}
$root=(Resolve-Path -LiteralPath $Directory).Path
$owned=@('WalletVault.exe','WalletVault.dll','walletvault-cli.exe','WalletVault-TpmHelper.exe','WalletVault-Monero.exe','monerod.exe')
$files=if($DaemonOnly){@(Get-Item -LiteralPath (Join-Path $root 'monerod.exe'))}else{@(Get-ChildItem -LiteralPath $root -File -Recurse)}
$verified=@()
foreach($file in $files){
    # Inspect all files, not just .exe: managed assemblies and native DLLs are PE too.
    $stream=[IO.File]::OpenRead($file.FullName)
    try{
        if($stream.Length -lt 64 -or $stream.ReadByte() -ne 77 -or $stream.ReadByte() -ne 90){continue}
        $stream.Position=60;$offsetBytes=New-Object byte[] 4
        if($stream.Read($offsetBytes,0,4) -ne 4){throw 'Invalid PE header.'}
        $offset=[BitConverter]::ToUInt32($offsetBytes,0)
        if($offset -gt $stream.Length-4){throw 'Invalid PE header offset.'}
        $stream.Position=$offset;$magic=New-Object byte[] 4
        if($stream.Read($magic,0,4) -ne 4 -or [BitConverter]::ToUInt32($magic,0) -ne 17744){throw 'Invalid PE signature.'}
    }finally{$stream.Dispose()}
    $signature=Get-AuthenticodeSignature -LiteralPath $file.FullName
    $publisher=$signature.SignerCertificate -and $signature.SignerCertificate.Thumbprint -eq $thumbprint
    # Preserve valid vendor signatures. Own binaries must use the selected publisher;
    # already-signed monerod must not change after its hash is compiled into WPF.
    if($signature.Status -ne 'Valid' -or ($owned -contains $file.Name -and (!$publisher -or !$signature.TimeStamperCertificate))){
        $arguments=@('sign','/sha1',$thumbprint,'/fd','SHA256','/tr',$TimestampServer,'/td','SHA256')
        if($CertificateStore -eq 'LocalMachine'){$arguments+=@('/sm')}
        $arguments+=@($file.FullName)
        & $tool @arguments
        if($LASTEXITCODE -ne 0){throw ('Authenticode signing failed: '+$file.Name)}
    }
    & $tool verify /pa /all $file.FullName
    if($LASTEXITCODE -ne 0){throw ('Authenticode verification failed: '+$file.Name)}
    $signature=Get-AuthenticodeSignature -LiteralPath $file.FullName
    if($signature.Status -ne 'Valid'){throw ('Untrusted package PE: '+$file.Name)}
    if($owned -contains $file.Name -and ($signature.SignerCertificate.Thumbprint -ne $thumbprint -or !$signature.TimeStamperCertificate)){throw ('Publisher or timestamp mismatch: '+$file.Name)}
    $verified+=@([ordered]@{file=$file.FullName.Substring($root.Length).TrimStart('\');sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant();signer=$signature.SignerCertificate.Thumbprint;status='Valid'})
}
if(!$verified.Count){throw 'No package PE files were verified.'}
$report=if($DaemonOnly){'monerod-signature-verification.json'}else{'windows-signature-verification.json'}
[ordered]@{schema=1;certificate_thumbprint=$thumbprint;files=$verified}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $root $report) -Encoding UTF8
Write-Output ('Authenticode verified '+$verified.Count+' PE file(s).')
