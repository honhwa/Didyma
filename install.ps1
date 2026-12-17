<#
.SYNOPSIS
    Installs (or with -Uninstall removes) Didyma for the current user in SSMS 22, using the
    VSIX installer that ships with SSMS. SSMS must be closed. No admin rights needed.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Uninstall,
    [string]$SsmsIdeDir = (Join-Path $env:ProgramW6432 'Microsoft SQL Server Management Studio 22\Release\Common7\IDE')
)

$ErrorActionPreference = 'Stop'
$installer = Join-Path $SsmsIdeDir 'VSIXInstaller.exe'
if (-not (Test-Path $installer)) { throw "VSIXInstaller.exe not found in '$SsmsIdeDir'." }
if (Get-Process -Name 'SSMS' -ErrorAction SilentlyContinue) { throw 'SSMS is running. Close every SSMS window first.' }

$instanceId = (Select-String (Join-Path $SsmsIdeDir 'SSMS.isolation.ini') -Pattern '^InstallationID=(\w+)').Matches[0].Groups[1].Value
[xml]$manifest = Get-Content (Join-Path $PSScriptRoot 'src\Didyma.Ssms\source.extension.vsixmanifest')
$id = $manifest.PackageManifest.Metadata.Identity.Id

function Invoke-Installer([string[]]$Arguments) {
    $p = Start-Process -FilePath $installer -ArgumentList $Arguments -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "VSIXInstaller exited with $($p.ExitCode); see the newest dd_VSIXInstaller_*.log in $env:TEMP." }
}

# Remove any earlier copy first, so the same version can be reinstalled while developing.
try { Invoke-Installer @('/quiet', "/instanceIds:$instanceId", "/uninstall:$id") } catch { }
if ($Uninstall) { Write-Host 'Uninstalled.'; return }

$vsix = Join-Path $PSScriptRoot "src\Didyma.Ssms\bin\$Configuration\net48\Didyma.Ssms.vsix"
if (-not (Test-Path $vsix)) { throw "No VSIX at $vsix. Run .\build.ps1 first." }
Invoke-Installer @('/quiet', "/instanceIds:$instanceId", "`"$vsix`"")
Write-Host 'Installed. Start SSMS 22 and open a query window.'
