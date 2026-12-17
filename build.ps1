<#
.SYNOPSIS
    Runs the tests and builds the SSMS 22 extension and its setup program.
#>
[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
& dotnet test (Join-Path $PSScriptRoot 'tests\Didyma.Core.Tests') -c $Configuration -nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
& dotnet build (Join-Path $PSScriptRoot 'src\Didyma.Installer') -c $Configuration -nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Write-Host "VSIX:  $(Join-Path $PSScriptRoot "src\Didyma.Ssms\bin\$Configuration\net48\Didyma.Ssms.vsix")"
Write-Host "Setup: $(Join-Path $PSScriptRoot "src\Didyma.Installer\bin\$Configuration\net48\Didyma-Setup.exe")"
