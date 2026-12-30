param([switch]$PrivacyOnly,[switch]$PlayOnly)
if ($PrivacyOnly -and $PlayOnly) { throw 'Choose only one Android variant' }
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$tools=Join-Path $PSScriptRoot '.tools'
$env:ANDROID_HOME=Join-Path $tools 'sdk'
$env:ANDROID_USER_HOME=Join-Path $tools 'android-user'
$env:GRADLE_USER_HOME=Join-Path $tools 'gradle-user'
$env:JAVA_HOME=Join-Path $tools 'zulu21.50.19-ca-jdk21.0.11-win_x64'
$env:Path="$env:JAVA_HOME\bin;$env:Path"
New-Item -ItemType Directory -Force $tools | Out-Null

function Install-StrataTool([string]$Url,[string]$Check,[string]$Folder,[string]$Digest=''){
    if(Test-Path (Join-Path $Folder $Check)){return}
    $zip=Join-Path $tools ($Url.Split('/')[-1])
    $sources=@($Url)
    if($Url -eq 'https://downloads.gradle.org/distributions/gradle-9.6.0-bin.zip' -and $Digest.Length -eq 64){
        $sources=@('https://mirrors.huaweicloud.com/gradle/gradle-9.6.0-bin.zip',
                   'https://mirrors.cloud.tencent.com/gradle/gradle-9.6.0-bin.zip',$Url)
    }
    $valid=$false
    foreach($source in $sources){
        Write-Output "Downloading $source"
        curl.exe --fail --silent --show-error --location --proto '=https' --retry 2 --retry-all-errors --connect-timeout 20 --max-time 1500 $source -o "$zip.part"
        if($LASTEXITCODE){Write-Warning "Download failed $LASTEXITCODE";continue}
        if($Digest){
            $algorithm=if($Digest.Length -eq 40){'SHA1'}else{'SHA256'}
            if((Get-FileHash "$zip.part" -Algorithm $algorithm).Hash -ne $Digest){
                Write-Warning 'Archive checksum mismatch'
                continue
            }
            Write-Output "Verified $algorithm"
        }
        Move-Item -LiteralPath "$zip.part" -Destination $zip -Force
        $valid=$true
        break
    }
    if(!$valid){throw "Could not download a valid archive for $Check"}
    New-Item -ItemType Directory -Force $Folder | Out-Null
    tar.exe -xf $zip -C $Folder
    if($LASTEXITCODE){throw 'Extraction failure'}
}
Install-StrataTool 'https://cdn.azul.com/zulu/bin/zulu21.50.19-ca-jdk21.0.11-win_x64.zip' 'zulu21.50.19-ca-jdk21.0.11-win_x64\bin\javac.exe' $tools
Install-StrataTool 'https://downloads.gradle.org/distributions/gradle-9.6.0-bin.zip' 'gradle-9.6.0\bin\gradle.bat' $tools 'bbaeb2fef8710818cf0e261201dab964c572f92b942812df0c3620d62a529a01'
Install-StrataTool 'https://dl.google.com/android/repository/commandlinetools-win-17093898_latest.zip' 'cmdline-tools\bin\sdkmanager.bat' "$tools\cli24" '967ec3b35648fec8bb5720e2745b04073767a1ce'
if($env:HTTPS_PROXY){
    $p=[uri]$env:HTTPS_PROXY
    $env:GRADLE_OPTS="-Dhttps.proxyHost=$($p.Host) -Dhttps.proxyPort=$($p.Port) -Dhttp.proxyHost=$($p.Host) -Dhttp.proxyPort=$($p.Port)"
}
$packages=@('platforms/android-37.2','build-tools/37.0.0','cmake/3.22.1','ndk/29.0.14206865')
foreach($package in $packages){
    $metadata=Join-Path $env:ANDROID_HOME "$package/package.xml"
    if(Test-Path -LiteralPath $metadata){continue}
    Write-Output "Installing $package"
    'n' | & "$tools\cli24\cmdline-tools\bin\android.exe" --no-metrics "--sdk=$env:ANDROID_HOME" sdk install $package
    if($LASTEXITCODE -or !(Test-Path -LiteralPath $metadata)){throw "SDK installation failed for $package"}
}
$bt="$env:ANDROID_HOME\build-tools\37.0.0"
New-Item -ItemType Directory -Force .tools\delivery | Out-Null
foreach ($variant in @(
    @{Flavor='Play'; Id='local.strata.rikkahub.debug'; File='Strata-RikkaHub-arm64.apk'}
    @{Flavor='Privacy'; Id='local.strata.rikkahub.privacy.debug'; File='Strata-RikkaHub-Privacy-arm64.apk'}
)) {
    if ($PrivacyOnly -and $variant.Flavor -ne 'Privacy') { continue }
    if ($PlayOnly -and $variant.Flavor -ne 'Play') { continue }
    $flavor=$variant.Flavor
    & "$tools\gradle-9.6.0\bin\gradle.bat" -p rikkahub --no-daemon --no-configuration-cache --max-workers=3 --console=plain ":app:assemble$($flavor)Debug" ":app:test$($flavor)DebugUnitTest" --tests 'local.strata.*'
    if($LASTEXITCODE){throw "$flavor build or test failed"}
    $apk=Get-ChildItem "rikkahub\app\build\outputs\apk\$flavor\debug\*.apk" | Where-Object Name -Match 'arm64-v8a' | Select-Object -First 1
    if(!$apk){throw "Missing $flavor ARM64 APK"}
    & "$bt\apksigner.bat" verify $apk.FullName
    if($LASTEXITCODE){throw 'APK signature verification failed'}
    $permissions=& "$bt\aapt.exe" dump permissions $apk.FullName
    if($LASTEXITCODE -or ($permissions -notcontains "package: $($variant.Id)") -or ($permissions -match 'android.permission.INTERNET') -or !($permissions -match 'android.permission.BLUETOOTH_CONNECT')){throw "$flavor package or permission check failed"}
    Copy-Item $apk.FullName (Join-Path '.tools\delivery' $variant.File) -Force
    & "$PSScriptRoot\publish-release.ps1" -Apk $variant.File
    Write-Output "Verified $($variant.Id) -> $($variant.File)"
}
Write-Output 'RIKKAHUB BUILD, TESTS AND PERMISSIONS PASSED'
