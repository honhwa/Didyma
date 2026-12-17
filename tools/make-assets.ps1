<#
.SYNOPSIS
    Builds the shipped images from the artwork in assets\source:
      app-icon-2k.png  -> didyma-icon-1024.png (tile cut out on a transparent background),
                          didyma.ico (raster from 48 px up, the vector mark below that),
                          didyma-90.png (VSIX icon), didyma-200.png (VSIX preview)
      hero-artwork.jpg -> installer-hero.jpg and docs\brand\hero.jpg (resized for shipping)
    Run it again only when the artwork changes; its output is committed.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$root = Split-Path $PSScriptRoot -Parent
$assets = Join-Path $root 'assets'

function Load([string]$path) {
    $b = New-Object Windows.Media.Imaging.BitmapImage
    $b.BeginInit(); $b.CacheOption = 'OnLoad'; $b.UriSource = [Uri]$path; $b.EndInit(); $b.Freeze()
    return (New-Object Windows.Media.Imaging.FormatConvertedBitmap $b, ([Windows.Media.PixelFormats]::Bgra32), $null, 0)
}

function Save-Png($source, [string]$path) {
    $e = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $e.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($source))
    $s = [IO.File]::Create($path); $e.Save($s); $s.Close()
}

function Save-Jpg($source, [string]$path, [int]$quality) {
    $e = New-Object Windows.Media.Imaging.JpegBitmapEncoder
    $e.QualityLevel = $quality
    $e.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($source))
    $s = [IO.File]::Create($path); $e.Save($s); $s.Close()
}

# Draws $source into a $w x $h bitmap with high-quality scaling, through an optional clip.
function Render($source, [int]$w, [int]$h, $rect, $clip) {
    $v = New-Object Windows.Media.DrawingVisual
    [Windows.Media.RenderOptions]::SetBitmapScalingMode($v, 'HighQuality')
    $dc = $v.RenderOpen()
    if ($clip) { $dc.PushClip($clip) }
    $dc.DrawImage($source, $rect)
    if ($clip) { $dc.Pop() }
    $dc.Close()
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $w, $h, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($v)
    return $bmp
}

# --- App icon: find the dark tile by scanning the middle row and column for the indigo body. ---
$icon = Load (Join-Path $assets 'source\app-icon-2k.png')
$W = $icon.PixelWidth; $H = $icon.PixelHeight
$pixels = New-Object byte[] ($W * $H * 4)
$icon.CopyPixels($pixels, $W * 4, 0)
function IsTile([int]$x, [int]$y) {
    $i = ($y * $W + $x) * 4
    $b = $pixels[$i]; $g = $pixels[$i + 1]; $r = $pixels[$i + 2]
    return ($b -gt $r + 25) -and ($b -gt $g + 25) -and (($r + $g + $b) / 3 -lt 150)
}
$mid = [int]($H / 2); $left = 0; while (-not (IsTile $left $mid)) { $left++ }
$right = $W - 1; while (-not (IsTile $right $mid)) { $right-- }
$midX = [int]($W / 2); $top = 0; while (-not (IsTile $midX $top)) { $top++ }
$bottom = $H - 1; while (-not (IsTile $midX $bottom)) { $bottom-- }
$tile = New-Object Windows.Rect ($left - 6), ($top - 6), ($right - $left + 12), ($bottom - $top + 12)
$radius = $tile.Width * 0.205
Write-Host "tile: $tile radius $([int]$radius)"

# Cut the tile out (rounded clip), centred on a transparent square with a small margin.
$size = 1024; $margin = 24
$scale = ($size - 2 * $margin) / [Math]::Max($tile.Width, $tile.Height)
$dest = New-Object Windows.Rect ($margin - $tile.X * $scale), ($margin - $tile.Y * $scale), ($W * $scale), ($H * $scale)
$clipRect = New-Object Windows.Rect $margin, $margin, ($tile.Width * $scale), ($tile.Height * $scale)
$clip = New-Object Windows.Media.RectangleGeometry $clipRect, ($radius * $scale), ($radius * $scale)
$icon1024 = Render $icon $size $size $dest $clip
Save-Png $icon1024 (Join-Path $assets 'didyma-icon-1024.png')

function Scaled([int]$px) { Render $icon1024 $px $px (New-Object Windows.Rect 0, 0, $px, $px) $null }
Save-Png (Scaled 90) (Join-Path $assets 'didyma-90.png')
Save-Png (Scaled 200) (Join-Path $assets 'didyma-200.png')

# --- .ico: the painting reads well from 48 px up; below that the flat vector mark stays crisp. ---
. (Join-Path $PSScriptRoot 'make-icons.ps1') -FunctionsOnly
$frames = @()
foreach ($px in 16, 24, 32, 48, 64, 128, 256) {
    if ($px -lt 48) { $frames += , (New-Mark $px) }
    else {
        $e = New-Object Windows.Media.Imaging.PngBitmapEncoder
        $e.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create((Scaled $px)))
        $m = New-Object IO.MemoryStream; $e.Save($m); $frames += , $m.ToArray()
    }
}
Write-Ico (Join-Path $assets 'didyma.ico') @(16, 24, 32, 48, 64, 128, 256) $frames

# --- Hero artwork: resized copies for the installer and the README. ---
$hero = Load (Join-Path $assets 'source\hero-artwork.jpg')
foreach ($target in @(@{ Path = (Join-Path $assets 'installer-hero.jpg'); Width = 1600 }, @{ Path = (Join-Path $root 'assets\readme\hero.jpg'); Width = 1600 })) {
    $w = $target.Width; $h = [int]($hero.PixelHeight * $w / $hero.PixelWidth)
    Save-Jpg (Render $hero $w $h (New-Object Windows.Rect 0, 0, $w, $h) $null) $target.Path 86
}
Get-ChildItem $assets -File | Select-Object Name, Length | Format-Table -AutoSize
