param([switch]$UpdateLauncher)
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish windows/Bridge.csproj -c Release --no-restore -o .tools/bridge-publish
    if($LASTEXITCODE){throw 'Bridge compilation failed'}
    & ./tests/run-tool-tests.ps1
    & ./publish-release.ps1 -BridgeSource .tools/bridge-publish -UpdateLauncher:$UpdateLauncher
} finally { Pop-Location }
