<#
.SYNOPSIS
    Renders the setup program's README screenshots without showing a window:
      assets\readme\setup-welcome.png  the welcome screen, Didyma's list open in the demo
      assets\readme\setup-done.png     the done screen
    Build first (dotnet build Didyma.slnx -c Release). It shows a sample SSMS 22, so the pictures
    are the same on every machine and SSMS need not be installed. Runs in Windows PowerShell (STA).
#>
[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') { throw 'WPF needs an STA thread: run it with powershell.exe -STA.' }
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$root = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $root "src\Didyma.Installer\bin\$Configuration\net48\Didyma-Setup.exe"
if (-not (Test-Path $exe)) { throw "Build the setup program first: $exe" }
$asm = [Reflection.Assembly]::LoadFrom($exe)
$private = [Reflection.BindingFlags]'Instance, NonPublic'
# The window's async code resumes through this, as it does inside the setup program.
[Threading.SynchronizationContext]::SetSynchronizationContext((New-Object Windows.Threading.DispatcherSynchronizationContext))

# Lets the window's async code, timers and animations run for $ms.
function Wait-Ui([int]$ms) {
    $frame = New-Object Windows.Threading.DispatcherFrame
    $timer = New-Object Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds($ms)
    $timer.add_Tick({ $timer.Stop(); $frame.Continue = $false }.GetNewClosure())
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Save-Window($window, [string]$name) {
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap ([int]$window.ActualWidth), ([int]$window.ActualHeight), 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($window)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $path = Join-Path $root "assets\readme\$name"
    $stream = [IO.File]::Create($path)
    try { $encoder.Save($stream) } finally { $stream.Close() }
    Write-Host "Saved $path"
}

$window = [Activator]::CreateInstance($asm.GetType('Didyma.Installer.MainWindow'))
$window.WindowStartupLocation = 'Manual'
$window.Left = -20000
$window.Top = -20000
$window.ShowActivated = $false
$window.Show()
Wait-Ui 400

# The first-run welcome for a sample SSMS 22, whatever this machine has.
$ssms = $asm.GetType('Didyma.Installer.SsmsInstall')
$targets = [Array]::CreateInstance($ssms, 1)
$targets[0] = [Activator]::CreateInstance($ssms, @('C:\SSMS', '22.1', 'Release', 'sample'))
$window.GetType().GetMethod('ShowWelcome', $private).Invoke($window, @(, $targets)) | Out-Null
$window.FindName('Demo').ShowStill()
Wait-Ui 450
Save-Window $window 'setup-welcome.png'

$window.GetType().GetMethod('ShowDone', $private).Invoke($window, @($false)) | Out-Null
Wait-Ui 1200
Save-Window $window 'setup-done.png'
$window.Close()
