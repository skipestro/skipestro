#Requires -Version 7.0
<#
.SYNOPSIS
    Builds the nodes into a folder the installers take them from.

.DESCRIPTION
    A self-contained build for 64-bit Windows, so that a node needs no .NET installed. This stands in for
    published releases: the installers' -Source points at what it writes.
#>
[CmdletBinding()]
param(
    # Where the builds go; each node gets a folder of its own inside.
    [string]$Output = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$master = Join-Path $Output 'master'

if (Test-Path $master) {
    Remove-Item $master -Recurse -Force
}

dotnet publish (Join-Path $root 'src' 'AgentSwarm.Master') --configuration Release --runtime win-x64 --self-contained --output $master
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host "Master built into $(Resolve-Path $master)."
