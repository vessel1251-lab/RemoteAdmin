# Builds RemoteAdmin.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src  = Join-Path $root 'src'
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

# --- generate the icon (monitor with a shield) if missing
$ico = Join-Path $src 'RemoteAdmin.ico'
if (-not (Test-Path $ico)) {
    Add-Type -AssemblyName System.Drawing
    $sizes = 16, 32, 48, 256
    $pngs = foreach ($s in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap $s, $s
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $k = $s / 32.0
        $frame = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(55, 55, 60))
        $g.FillRectangle($frame, [single](1*$k), [single](3*$k), [single](30*$k), [single](20*$k))
        $scr = New-Object System.Drawing.Drawing2D.LinearGradientBrush ((New-Object System.Drawing.Rectangle 0, 0, $s, $s), [System.Drawing.Color]::FromArgb(40, 110, 200), [System.Drawing.Color]::FromArgb(110, 190, 250), 90)
        $g.FillRectangle($scr, [single](3*$k), [single](5*$k), [single](26*$k), [single](16*$k))
        $g.FillRectangle($frame, [single](13*$k), [single](23*$k), [single](6*$k), [single](4*$k))
        $g.FillRectangle($frame, [single](8*$k), [single](27*$k), [single](16*$k), [single](3*$k))
        $pts = @(
            (New-Object System.Drawing.PointF ([single](16*$k)), ([single](7*$k))),
            (New-Object System.Drawing.PointF ([single](22*$k)), ([single](9*$k))),
            (New-Object System.Drawing.PointF ([single](21*$k)), ([single](15*$k))),
            (New-Object System.Drawing.PointF ([single](16*$k)), ([single](20*$k))),
            (New-Object System.Drawing.PointF ([single](11*$k)), ([single](15*$k))),
            (New-Object System.Drawing.PointF ([single](10*$k)), ([single](9*$k))))
        $g.FillPolygon([System.Drawing.Brushes]::Gold, $pts)
        $g.DrawPolygon((New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(120, 90, 0)), ([single][Math]::Max(1, $k))), $pts)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        , $ms.ToArray()
    }
    $fs = [System.IO.File]::Create($ico)
    $w = New-Object System.IO.BinaryWriter $fs
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $d = $pngs[$i]
        $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$d.Length); $w.Write([uint32]$offset)
        $offset += $d.Length
    }
    foreach ($d in $pngs) { $w.Write($d) }
    $w.Close()
}

$out = Join-Path $root 'RemoteAdmin.exe'
& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    "/out:$out" "/win32icon:$ico" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Xml.dll `
    (Join-Path $src 'RemoteAdmin.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $out"
