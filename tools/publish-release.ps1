<#
.SYNOPSIS
    Builds the version in the manifest and publishes it as a GitHub release with Didyma-Setup.exe,
    Didyma.vsix and that version's CHANGELOG.md section as the release notes.
.DESCRIPTION
    Run it on the tagged commit, after pushing the tag (vX.Y.Z). The GitHub token comes from Git
    Credential Manager, the repository from the origin remote. Running it again for the same version
    replaces the notes and the files of that release.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

$manifest = Get-Content (Join-Path $root 'src\Didyma.Ssms\source.extension.vsixmanifest') -Raw
$version = [regex]::Match($manifest, '<Identity\b[^>]*\bVersion="([^"]+)"').Groups[1].Value
$tag = "v$version"

$changelog = Get-Content (Join-Path $root 'CHANGELOG.md') -Raw -Encoding UTF8
$section = [regex]::Match($changelog, "(?ms)^## $([regex]::Escape($version)) [^\r\n]*\r?\n(.*?)(?=^## |\z)")
if (-not $section.Success) { throw "CHANGELOG.md has no section for $version." }
$notes = $section.Groups[1].Value.Trim()

# What is published must be exactly the tagged commit, and the tag must already be on GitHub.
if (git -C $root status --porcelain) { throw "The working tree has uncommitted changes." }
if ((git -C $root rev-parse HEAD) -ne (git -C $root rev-parse "$tag^{commit}")) { throw "HEAD is not $tag." }
git -C $root ls-remote --exit-code --tags origin "refs/tags/$tag" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Push $tag first." }

& (Join-Path $root 'build.ps1') -Configuration Release

$origin = git -C $root remote get-url origin
$repo = [regex]::Match($origin, 'github\.com[/:]([^/]+/[^/]+?)(\.git)?$').Groups[1].Value
if (-not $repo) { throw "origin is not a GitHub repository: $origin" }
$token = (("protocol=https`nhost=github.com`n`n" | git credential fill) | Where-Object { $_ -like 'password=*' }) -replace '^password=', ''
if (-not $token) { throw "Git Credential Manager has no GitHub token; push once to sign in." }

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$headers = @{
    Authorization          = "Bearer $token"
    Accept                 = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'           = 'didyma-publish-release'
}
$api = "https://api.github.com/repos/$repo"

$release = $null
try
{
    $release = Invoke-RestMethod "$api/releases/tags/$tag" -Headers $headers
}
catch
{
    if ([int]$_.Exception.Response.StatusCode -ne 404) { throw }
}

$body = [Text.Encoding]::UTF8.GetBytes((@{ tag_name = $tag; name = "Didyma $version"; body = $notes } | ConvertTo-Json))
$release = if ($release)
{
    Invoke-RestMethod "$api/releases/$($release.id)" -Method Patch -Headers $headers -Body $body -ContentType 'application/json; charset=utf-8'
}
else
{
    Invoke-RestMethod "$api/releases" -Method Post -Headers $headers -Body $body -ContentType 'application/json; charset=utf-8'
}

$files = [ordered]@{
    'Didyma-Setup.exe' = Join-Path $root 'src\Didyma.Installer\bin\Release\net48\Didyma-Setup.exe'
    'Didyma.vsix'      = Join-Path $root 'src\Didyma.Ssms\bin\Release\net48\Didyma.Ssms.vsix'
}
foreach ($name in $files.Keys)
{
    foreach ($old in @($release.assets | Where-Object { $_.name -eq $name }))
    {
        Invoke-RestMethod "$api/releases/assets/$($old.id)" -Method Delete -Headers $headers | Out-Null
    }
    $upload = "https://uploads.github.com/repos/$repo/releases/$($release.id)/assets?name=$name"
    Invoke-RestMethod $upload -Method Post -Headers $headers -InFile $files[$name] -ContentType 'application/octet-stream' | Out-Null
}

Write-Host "Published $($release.html_url)"
