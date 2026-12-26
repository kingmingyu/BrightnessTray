# Builds BrightnessTray.exe with the C# compiler that ships with Windows. No installs needed.
# (ASCII only: Windows PowerShell 5.1 misreads non-ASCII scripts saved without a BOM.)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src  = Join-Path $root 'src'
$fx   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$ico  = Join-Path $src 'app.ico'

# Draw the sun icon at several sizes and pack them as PNG entries in one .ico
Add-Type -AssemblyName System.Drawing
$pngs = @()
$sizes = 16, 20, 24, 32, 48, 256
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $color = [System.Drawing.Color]::FromArgb(255, 240, 165, 60)
    $brush = New-Object System.Drawing.SolidBrush $color
    $pen = New-Object System.Drawing.Pen $color, ($s * 0.09)
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $c = $s / 2
    $r = $s * 0.21
    $g.FillEllipse($brush, [single]($c - $r), [single]($c - $r), [single]($r * 2), [single]($r * 2))
    for ($i = 0; $i -lt 8; $i++) {
        $a = [Math]::PI / 4 * $i
        $cos = [Math]::Cos($a); $sin = [Math]::Sin($a)
        $g.DrawLine($pen, [single]($c + $cos * $s * 0.33), [single]($c + $sin * $s * 0.33),
                          [single]($c + $cos * $s * 0.43), [single]($c + $sin * $s * 0.43))
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    $bmp.Dispose()
}
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = [byte]($sizes[$i] % 256)   # 256 is stored as 0
    $w.Write($dim); $w.Write($dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Flush()
[System.IO.File]::WriteAllBytes($ico, $out.ToArray())

& "$fx\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    "/out:$root\BrightnessTray.exe" "/win32icon:$ico" "/win32manifest:$src\app.manifest" `
    "/resource:$src\Popup.xaml,Popup.xaml" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Xaml.dll `
    "/r:$fx\WPF\WindowsBase.dll" "/r:$fx\WPF\PresentationCore.dll" "/r:$fx\WPF\PresentationFramework.dll" `
    "$src\App.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Get-Item "$root\BrightnessTray.exe" | Select-Object Name, Length
