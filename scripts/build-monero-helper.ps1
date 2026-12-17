param(
    [string]$Source = 'local\monero-official-src',
    [string]$Build = 'local\monero-official-windows-build',
    [string]$MsysRoot = 'C:\msys64',
    [string]$Output = 'artifacts\windows-x64'
)
$ErrorActionPreference='Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
$pin='85f036ba7019cd36f08e8a38a27c37ea7b522618'
if(!(Test-Path $Source)){git clone --branch v0.18.5.4 --recurse-submodules https://github.com/monero-project/monero.git $Source;if($LASTEXITCODE -ne 0){throw 'Official Monero clone failed'}}
if((git -C $Source rev-parse HEAD).Trim() -ne $pin){throw 'Official Monero source commit mismatch'}
if(git -C $Source status --porcelain --untracked-files=no){throw 'Official Monero tracked source must be unmodified'}
$modules=git -C $Source submodule status --recursive
if($LASTEXITCODE -ne 0 -or ($modules | Where-Object {$_ -match '^[+\-U]'})){throw 'Official Monero submodules do not match pinned source'}
$bash=Join-Path $MsysRoot 'usr\bin\bash.exe'
if(!(Test-Path $bash)){throw 'Install the documented MSYS2 UCRT64 build dependencies first'}
# Upstream CMake detects the MinGW include root by this conventional alias.
if(!(Test-Path (Join-Path $MsysRoot 'mingw64'))){New-Item -ItemType Junction -Path (Join-Path $MsysRoot 'mingw64') -Target (Join-Path $MsysRoot 'ucrt64')|Out-Null}
$sourcePath=(Resolve-Path $Source).Path.Replace('\','/')
$buildPath=[IO.Path]::GetFullPath($Build).Replace('\','/')
$adapterPath=(Resolve-Path 'apps\monero-helper').Path.Replace('\','/')
if(($sourcePath+$buildPath+$adapterPath).Contains("'")){throw 'Build paths cannot contain single quotes'}
$env:MSYSTEM='UCRT64';$env:CHERE_INVOKING='yes'
$ErrorActionPreference='Continue'
& $bash -lc 'bash scripts/monero-deps.sh'
if($LASTEXITCODE -ne 0){throw 'Monero dependency download or verification failed'}
$deps=(Resolve-Path 'local/monero-deps/ucrt64').Path.Replace('\','/')
$roots="'-DBOOST_ROOT=$deps' -DBOOST_IGNORE_SYSTEM_PATHS=ON '-DOPENSSL_ROOT_DIR=$deps' '-DOPENSSL_INCLUDE_DIR=$deps/include' '-DOPENSSL_SSL_LIBRARY=$deps/lib/libssl.dll.a' '-DOPENSSL_CRYPTO_LIBRARY=$deps/lib/libcrypto.dll.a'"
$roots+=" '-DUNBOUND_INCLUDE_DIR=$deps/include' '-DUNBOUND_LIBRARIES=$deps/lib/libunbound.a'"
& $bash -lc "cmake $roots -S '$sourcePath' -B '$buildPath' -G Ninja -DCMAKE_BUILD_TYPE=Release -DARCH=default -DARCH_ID=x86_64 -DMANUAL_SUBMODULES=1 -DBUILD_TESTS=OFF -DBUILD_GUI_DEPS=OFF -DUSE_DEVICE_TREZOR=OFF '-DCMAKE_PROJECT_monero_INCLUDE=$adapterPath/inject.cmake' '-DWV_MONERO_HELPER_SOURCE=$adapterPath' -DCMAKE_POLICY_VERSION_MINIMUM=3.5"
if($LASTEXITCODE -ne 0){throw 'Official Monero configure failed'}
$log=Join-Path $buildPath 'compile.log'
& $bash -lc "cmake --build '$buildPath' --target WalletVault-Monero -j3" 2>&1 | Tee-Object -FilePath $log
if($LASTEXITCODE -ne 0){
    if($env:GITHUB_ACTIONS){
        Select-String -Path $log -Pattern '(?:^|\s)(?:fatal )?error:|undefined reference|cannot find|killed signal' |
            Select-Object -First 3 | ForEach-Object { Write-Output "::error::$($_.Line.Replace('%','%25'))" }
    }
    throw 'Official Monero build failed'
}
$ErrorActionPreference='Stop'
New-Item -ItemType Directory -Path $Output -Force|Out-Null
$bin=Join-Path $MsysRoot 'ucrt64\bin'
$inspect=Join-Path $bin 'objdump.exe'
$pending=[Collections.Generic.Queue[string]]::new()
$pending.Enqueue((Join-Path $buildPath 'WalletVault-Monero.exe'))
$seen=@{}
while($pending.Count){
    $file=$pending.Dequeue();$name=[IO.Path]::GetFileName($file)
    if($seen.ContainsKey($name)){continue};$seen[$name]=$true
    if($name -ieq 'msys-2.0.dll'){throw 'Product helper must not depend on MSYS runtime'}
    Copy-Item -LiteralPath $file -Destination (Join-Path $Output $name) -Force
    $imports=& $inspect -p $file
    if($LASTEXITCODE -ne 0){throw 'Cannot inspect native helper imports'}
    foreach($line in $imports){if($line -match 'DLL Name:\s*(\S+)'){
        $dll=$Matches[1];$candidate=Join-Path "$deps/bin" $dll
        if(!(Test-Path $candidate)){$candidate=Join-Path $bin $dll}
        if(Test-Path $candidate){$pending.Enqueue($candidate)}
        elseif(!(Test-Path (Join-Path "$env:WINDIR\System32" $dll)) -and $dll -notlike 'api-ms-win-*'){throw "Missing native dependency: $dll"}
    }}
}
# Production build only; the fakechain test helper is never copied.
Write-Output "Official Monero wallet2 helper and $($seen.Count-1) native runtime libraries: $Output"
