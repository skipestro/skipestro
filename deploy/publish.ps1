#Requires -Version 7.0
<#
.SYNOPSIS
    Builds the nodes into a folder the installers take them from.

.DESCRIPTION
    A self-contained build of the master and of the worker for 64-bit Windows, so that a node needs no .NET
    installed, and the sidecar's sources with their lock file, which the worker's installer turns into a Python
    environment of its own. This stands in for published releases: the installers' -Source points at what it
    writes.

    Every part carries the version GitVersion works out for the commit built (GitVersion.yml): the nodes as
    their product version, with the commit after a '+', the sidecar in its pyproject.toml. It needs the full
    history of the repository, not a shallow clone.
#>
[CmdletBinding()]
param(
    # Where the builds go; each part gets a folder of its own inside.
    [string]$Output = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')

dotnet tool restore --tool-manifest (Join-Path $root '.config' 'dotnet-tools.json') | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "dotnet tool restore failed with exit code $LASTEXITCODE."
}

$gitVersion = dotnet tool run dotnet-gitversion $root /output json
if ($LASTEXITCODE -ne 0) {
    throw "GitVersion failed with exit code $LASTEXITCODE."
}

$version = $gitVersion | Out-String | ConvertFrom-Json
Write-Host "Building version $($version.SemVer)."

foreach ($node in @('Master', 'Worker')) {
    $target = Join-Path $Output $node.ToLowerInvariant()
    if (Test-Path $target) {
        Remove-Item $target -Recurse -Force
    }

    dotnet publish (Join-Path $root 'src' "AgentSwarm.$node") --configuration Release --runtime win-x64 --self-contained --output $target "-p:Version=$($version.SemVer)"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish of the $node failed with exit code $LASTEXITCODE."
    }

    Write-Host "$node built into $(Resolve-Path $target)."
}

$sidecar = Join-Path $Output 'sidecar'
if (Test-Path $sidecar) {
    Remove-Item $sidecar -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $sidecar | Out-Null
Copy-Item (Join-Path $root 'sidecar' 'pyproject.toml'), (Join-Path $root 'sidecar' 'uv.lock') $sidecar
Copy-Item (Join-Path $root 'sidecar' 'src') $sidecar -Recurse
Get-ChildItem $sidecar -Recurse -Directory -Filter '__pycache__' | Remove-Item -Recurse -Force

# Python versions have no room for a pre-release label made of a branch name: the sidecar takes the numbers only.
$pyproject = Join-Path $sidecar 'pyproject.toml'
$text = Get-Content $pyproject -Raw
$stamped = $text -replace '(?m)^version = ".*"$', "version = `"$($version.MajorMinorPatch)`""
if ($stamped -eq $text -and $text -notmatch "(?m)^version = `"$([regex]::Escape($version.MajorMinorPatch))`"$") {
    throw "No version line to stamp in '$pyproject'."
}

Set-Content -Path $pyproject -Value $stamped -NoNewline -Encoding utf8NoBOM
Write-Host "Sidecar sources copied into $(Resolve-Path $sidecar)."
Write-Host "Version $($version.SemVer) built into $(Resolve-Path $Output)."
