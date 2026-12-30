param([string]$Apk,[string]$BridgeSource,[switch]$UpdateLauncher)
$ErrorActionPreference='Stop'
$release=Join-Path $PSScriptRoot 'Release'
$archive=Join-Path $release 'History'
New-Item -ItemType Directory -Path $archive -Force | Out-Null
if($BridgeSource){
    $edge=@("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe","$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe","$env:LOCALAPPDATA\Microsoft\Edge\Application\msedge.exe") |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if($edge){
        $site=Join-Path $env:LOCALAPPDATA 'StrataBluetooth\EdgeProfiles\x.com'
        $login=(New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $release 'X - Login.lnk'))
        $login.TargetPath=$edge
        $login.Arguments='--user-data-dir="'+$site+'" --disable-sync --disable-extensions --disable-background-mode --no-first-run --no-default-browser-check --new-window https://x.com/'
        $login.WorkingDirectory=Split-Path $edge
        $login.Save()
    }
}
if ($Apk) {
    if ($Apk -notin @('Strata-RikkaHub-arm64.apk','Strata-RikkaHub-Privacy-arm64.apk')) {throw 'Unknown APK'}
    $src=Get-Item -LiteralPath (Join-Path "$PSScriptRoot\.tools\delivery" $Apk)
    $hash=(Get-FileHash -LiteralPath $src.FullName).Hash
    $stamp=$src.LastWriteTime.ToString('yyyyMMdd-HHmmss')+'-'+$hash.Substring(0,10)
    $saved=Join-Path $archive "$stamp-$Apk"
    Copy-Item -LiteralPath $src.FullName -Destination $saved -Force
    if ((Get-FileHash -LiteralPath $saved).Hash -ne $hash) {throw 'APK copy mismatch'}
    $latest=Join-Path $release $Apk
    Copy-Item -LiteralPath $saved -Destination "$latest.new" -Force
    Move-Item -LiteralPath "$latest.new" -Destination $latest -Force
}
if ($BridgeSource) {
    $src=(Resolve-Path -LiteralPath $BridgeSource).Path
    $target=Join-Path $release ('Bridge\'+(Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    foreach($name in 'Bridge.exe','Bridge.dll','Bridge.runtimeconfig.json','Bridge.deps.json','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll'){
        $file=Join-Path $src $name
        Copy-Item -LiteralPath $file -Destination $target
        if ((Get-FileHash $file).Hash -ne (Get-FileHash (Join-Path $target $name)).Hash){throw 'Bridge copy mismatch'}
    }
    $exe=Join-Path $target 'Bridge.exe'
    $link=(New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $release 'Bridge.lnk'))
    $link.TargetPath=$exe
    $link.WorkingDirectory=$target
    $link.Save()
    if($UpdateLauncher){
        $paths=Join-Path $env:LOCALAPPDATA 'StrataBluetooth\launch-paths.txt'
        if(Test-Path -LiteralPath $paths){
            $config=[IO.File]::ReadAllLines($paths)
            if($config.Length -lt 2 -or !(Test-Path -LiteralPath $config[0])){throw 'Unexpected Strata launcher configuration'}
            $config[1]=$exe
            [IO.File]::WriteAllLines("$paths.new",$config)
            [IO.File]::Replace("$paths.new",$paths,"$paths.bak")
        }
    }
    Write-Output $exe
}
