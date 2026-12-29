param([ValidateSet('describe','retry','show','both','explicit','follow','phone')] [string]$Case='describe')
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$img=[System.Drawing.Bitmap]::new(480,320)
$g=[System.Drawing.Graphics]::FromImage($img)
$tmp=Join-Path $PSScriptRoot ("route-"+[guid]::NewGuid().ToString()+".jpg")
try {
    $g.FillRectangle([System.Drawing.Brushes]::Blue,0,0,240,320)
    $g.FillRectangle([System.Drawing.Brushes]::Orange,240,0,240,320)
    $img.Save($tmp,[System.Drawing.Imaging.ImageFormat]::Jpeg)
    & "$PSScriptRoot/bin/Debug/net9.0-windows10.0.19041.0/Tests.exe" --route $Case $tmp
    if($LASTEXITCODE){throw "Route test failed: $Case"}
} finally {
    $g.Dispose()
    $img.Dispose()
    if(Test-Path -LiteralPath $tmp){Remove-Item -LiteralPath $tmp}
}
