[CmdletBinding()]
param(
    [switch]$Live,
    [string[]]$Cases = @('all')
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Tests.csproj'
if (!$Live -and $PSBoundParameters.ContainsKey('Cases')) { throw 'Select -Live to run prompt cases.' }
$filter = $Cases -join ','
$prompts = Join-Path $PSScriptRoot 'prompts.json'
if ($Live -and $filter -ne 'all') {
    $valid = (Get-Content -Raw -LiteralPath $prompts | ConvertFrom-Json).id
    foreach ($id in $filter.Split(',')) {
        if ($valid -cnotcontains $id) { throw "Unknown prompt ID $id" }
    }
}
dotnet run --project $project --no-restore -v:q -- --regression
if ($LASTEXITCODE -ne 0) { throw 'Tool replay failed.' }
dotnet run --project $project --no-build
if ($LASTEXITCODE -ne 0) { throw 'Bridge tests failed.' }
if ($Live) {
    dotnet run --project $project --no-build -- --prompts $prompts $filter
    if ($LASTEXITCODE -ne 0) { throw 'Live prompt tests failed.' }
}
