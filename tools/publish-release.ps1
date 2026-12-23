<#
.SYNOPSIS
    Builds the version in the manifest and publishes it as a GitHub release with Didyma-Setup.exe,
    Didyma.vsix, update.json and that version's CHANGELOG.md section as the release notes. Installed
    copies of Didyma read update.json from the latest release and update themselves with that setup.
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

# From the list rather than by tag: a draft left by a failed run has no tag address.
$release = (Invoke-RestMethod "$api/releases?per_page=30" -Headers $headers) | Where-Object { $_.tag_name -eq $tag } | Select-Object -First 1

# A new release stays a draft until its files are there: published, it is the version every Didyma updates to.
$draft = -not $release -or $release.draft
$body = [Text.Encoding]::UTF8.GetBytes((@{ tag_name = $tag; name = "Didyma $version"; body = $notes; draft = $draft } | ConvertTo-Json))
$release = if ($release)
{
    Invoke-RestMethod "$api/releases/$($release.id)" -Method Patch -Headers $headers -Body $body -ContentType 'application/json; charset=utf-8'
}
else
{
    Invoke-RestMethod "$api/releases" -Method Post -Headers $headers -Body $body -ContentType 'application/json; charset=utf-8'
}

$setup = Join-Path $root 'src\Didyma.Installer\bin\Release\net48\Didyma-Setup.exe'
$update = Join-Path (Split-Path $setup) 'update.json'
$facts = [ordered]@{ version = $version; size = (Get-Item $setup).Length; sha256 = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant() }
[IO.File]::WriteAllText($update, ($facts | ConvertTo-Json))

function Remove-Asset([string]$name)
{
    foreach ($old in @($release.assets | Where-Object { $_.name -eq $name }))
    {
        Invoke-RestMethod "$api/releases/assets/$($old.id)" -Method Delete -Headers $headers | Out-Null
    }
}

# update.json goes first and comes back last, so it never describes a setup program that is not there; the others are missing only while their successor uploads.
Remove-Asset 'update.json'
$files = [ordered]@{
    'Didyma-Setup.exe' = $setup
    'Didyma.vsix'      = Join-Path $root 'src\Didyma.Ssms\bin\Release\net48\Didyma.Ssms.vsix'
    'update.json'      = $update
}
foreach ($name in $files.Keys)
{
    if ($name -ne 'update.json') { Remove-Asset $name }
    $upload = "https://uploads.github.com/repos/$repo/releases/$($release.id)/assets?name=$name"
    Invoke-RestMethod $upload -Method Post -Headers $headers -InFile $files[$name] -ContentType 'application/octet-stream' | Out-Null
}

if ($draft)
{
    $release = Invoke-RestMethod "$api/releases/$($release.id)" -Method Patch -Headers $headers -Body '{"draft":false,"make_latest":"true"}' -ContentType 'application/json'
}

Write-Host "Published $($release.html_url)"
