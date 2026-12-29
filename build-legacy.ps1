param([switch]$AcceptAndroidSdkLicense)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$tools=Join-Path $PSScriptRoot '.tools'
New-Item -ItemType Directory -Force $tools | Out-Null
$env:ANDROID_HOME=Join-Path $tools 'sdk'
$env:ANDROID_USER_HOME=Join-Path $tools 'android-user'
$env:GRADLE_USER_HOME=Join-Path $tools 'gradle-user'
$env:JAVA_HOME=Join-Path $tools 'zulu17.66.19-ca-jdk17.0.19-win_x64'
$env:Path="$env:JAVA_HOME\bin;$env:Path"
function Install-Archive([string]$Url,[string]$Check,[string]$Hash=''){
    if(Test-Path (Join-Path $tools $Check)){return}
    $zip=Join-Path $tools ($Url.Split('/')[-1])
    Write-Output "Fetching $Url"
    curl.exe -fLSs --retry 3 --connect-timeout 20 --max-time 1200 $Url -o $zip
    if($LASTEXITCODE){throw "Download failed $LASTEXITCODE"}
    if($Hash -and (Get-FileHash $zip).Hash -ne $Hash){throw 'Hash mismatch'}
    tar.exe -xf $zip -C $tools
    if($LASTEXITCODE){throw 'Extract failed'}
}
Install-Archive 'https://cdn.azul.com/zulu/bin/zulu17.66.19-ca-jdk17.0.19-win_x64.zip' 'zulu17.66.19-ca-jdk17.0.19-win_x64\bin\javac.exe'
Install-Archive 'https://downloads.gradle.org/distributions/gradle-8.9-bin.zip' 'gradle-8.9\bin\gradle.bat' 'd725d707bfabd4dfdc958c624003b3c80accc03f7037b5122c4b1d0ef15cecab'
Install-Archive 'https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip' 'cmdline-tools\bin\sdkmanager.bat'
$proxyOptions=@()
if($env:HTTPS_PROXY){
    $proxy=[uri]$env:HTTPS_PROXY
    $proxyOptions=@('--proxy=http',"--proxy_host=$($proxy.Host)","--proxy_port=$($proxy.Port)")
    $env:GRADLE_OPTS="-Dhttps.proxyHost=$($proxy.Host) -Dhttps.proxyPort=$($proxy.Port) -Dhttp.proxyHost=$($proxy.Host) -Dhttp.proxyPort=$($proxy.Port)"
}
if(!(Test-Path "$env:ANDROID_HOME\platforms\android-35\android.jar") -or !(Test-Path "$env:ANDROID_HOME\build-tools\35.0.0\aapt2.exe")){
    if(!$AcceptAndroidSdkLicense){throw 'Android SDK license approval required'}
    Write-Output 'Installing SDK 35'
    New-Item -ItemType Directory -Force $env:ANDROID_HOME | Out-Null
    @('y','y','y','y') | & "$tools\cmdline-tools\bin\sdkmanager.bat" "--sdk_root=$env:ANDROID_HOME" @proxyOptions 'platforms;android-35' 'build-tools;35.0.0' 'platform-tools'
    if($LASTEXITCODE -or !(Test-Path "$env:ANDROID_HOME\platforms\android-35\android.jar")){throw 'SDK setup failed'}
}
& "$tools\gradle-8.9\bin\gradle.bat" -p android --no-daemon --max-workers=3 --console=plain assembleDebug testDebugUnitTest
if($LASTEXITCODE){throw 'Android build or test failure'}
Get-ChildItem android\build\outputs\apk\debug\*.apk | Select-Object FullName,Length
Write-Output 'BUILD AND TEST COMPLETE'
