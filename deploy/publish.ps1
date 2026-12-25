#Requires -Version 7.0
<#
.SYNOPSIS
    Builds the nodes into a folder the installers take them from.

.DESCRIPTION
    A self-contained build of the master and of the worker for 64-bit Windows, so that a node needs no .NET
    installed. This stands in for published releases: the installers' -Source points at what it writes.

    Both carry the version GitVersion works out for the commit built (GitVersion.yml) as their product version, with
    the commit after a '+'. It needs the full history of the repository, not a shallow clone.
#>
[CmdletBinding()]
param(
    # Where the builds go; each node gets a folder of its own inside.
    [string]$Output = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')

dotnet tool restore --tool-manifest (Join-Path $root '.config' 'dotnet-tools.json') | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "dotnet tool restore failed with exit code $LASTEXITCODE."
}

# dotnet looks for the tool's manifest from the current folder up, wherever this script lies.
Push-Location $root
try { $gitVersion = dotnet tool run dotnet-gitversion $root /output json }
finally { Pop-Location }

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

Write-Host "Version $($version.SemVer) built into $(Resolve-Path $Output)."
