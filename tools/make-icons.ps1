<#
.SYNOPSIS
    The flat Didyma mark (docs\brand\didyma-mark.svg, redrawn with WPF shapes) as PNG bytes, and an
    .ico writer. make-assets.ps1 dot-sources this with -FunctionsOnly; run alone it writes an .ico of
    the flat mark at every size.
#>
param([switch]$FunctionsOnly)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function New-Mark([int]$size) {
    $night = [Windows.Media.Color]::FromRgb(0x1B, 0x14, 0x46)
    $gold = [Windows.Media.Color]::FromRgb(0xFF, 0xC2, 0x3D)
    $violet = [Windows.Media.Color]::FromRgb(0x8C, 0x7B, 0xFF)
    $visual = New-Object Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 128.0), ($size / 128.0)))
    $dc.DrawRoundedRectangle((New-Object Windows.Media.SolidColorBrush $night), $null, (New-Object Windows.Rect 0, 0, 128, 128), 28, 28)
    $dc.DrawGeometry((New-Object Windows.Media.SolidColorBrush $gold), $null,
        [Windows.Media.Geometry]::Parse('M12 64C29 35 48 26 64 26S99 35 116 64C99 93 80 102 64 102S29 93 12 64Z'))
    $dc.DrawEllipse((New-Object Windows.Media.SolidColorBrush $violet), $null, (New-Object Windows.Point 64, 64), 25, 25)
    $dc.DrawRoundedRectangle((New-Object Windows.Media.SolidColorBrush $night), $null, (New-Object Windows.Rect 59, 45, 10, 38), 3, 3)
    $dc.Pop()
    $dc.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object IO.MemoryStream
    $encoder.Save($stream)
    return ,$stream.ToArray()
}

# An .ico is a directory of PNG frames (Windows Vista and later read PNG frames directly).
function Write-Ico([string]$path, [int[]]$sizes, $frames) {
    $ico = New-Object IO.MemoryStream
    $writer = New-Object IO.BinaryWriter $ico
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $bytes = $frames[$i]
        $writer.Write([byte]($s % 256)); $writer.Write([byte]($s % 256)); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$bytes.Length); $writer.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($bytes in $frames) { $writer.Write($bytes) }
    $writer.Flush()
    [IO.File]::WriteAllBytes($path, $ico.ToArray())
}

if ($FunctionsOnly) { return }

$assets = Join-Path (Split-Path $PSScriptRoot -Parent) 'assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$sizes = 16, 24, 32, 48, 64, 128, 256
Write-Ico (Join-Path $assets 'didyma-flat.ico') $sizes ($sizes | ForEach-Object { , (New-Mark $_) })
Write-Host "Wrote $assets\didyma-flat.ico"
