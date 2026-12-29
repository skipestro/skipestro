#Requires -Version 7.0
<#
.SYNOPSIS
    Publishes what publish.ps1 built and signed as a pre-release on GitHub.

.DESCRIPTION
    Run by CI for every commit on master (.github/workflows/ci.yml). The release is tagged 'release-<version>', where
    skipestro upgrade finds it. It becomes a public one by taking the mark of a pre-release off it on GitHub, with the same files.

    Run again after a failure, it starts the upload anew. A version that is published is left alone.

    It takes the GitHub CLI, signed in or with GH_TOKEN, as somebody who may write to the repository's contents.

.EXAMPLE
    pwsh deploy/release-github.ps1 -Repository acme/skipestro
#>
[CmdletBinding()]
param(
    # Owner and name on GitHub.
    [Parameter(Mandatory)]
    [string]$Repository,

    # The release publish.ps1 wrote, of the commit that is checked out.
    [string]$Release = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'release')
)

$ErrorActionPreference = 'Stop'

function Invoke-Native([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program $($Arguments -join ' ') failed with exit code $LASTEXITCODE." }
}

$manifestPath = Join-Path $Release 'manifest.json'
$signaturePath = Join-Path $Release 'manifest.json.sig'
foreach ($path in $manifestPath, $signaturePath) {
    if (-not (Test-Path $path -PathType Leaf)) { throw "There is no $path, so there is no signed release to publish." }
}

$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
$version = $manifest.version.Split('+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Only versions of master are released, not $version." }

$files = @($manifest.files.name | ForEach-Object { Join-Path $Release $_ }) + $signaturePath + $manifestPath
$commit = Invoke-Native git @('-C', $PSScriptRoot, 'rev-parse', 'HEAD')

# Not a plain version, which GitVersion would count from.
$tag = "release-$version"
$known = Invoke-Native gh @('release', 'list', '--repo', $Repository, '--limit', '1000', '--json', 'tagName,isDraft') |
    Out-String | ConvertFrom-Json | Where-Object tagName -eq $tag
if ($known | Where-Object { -not $_.isDraft }) {
    Write-Host "Version $version is published already."
    return
}

foreach ($draft in $known) {
    Write-Host "Removing the draft an upload of version $version left that was cut off."
    Invoke-Native gh @('release', 'delete', $tag, '--repo', $Repository, '--yes')
}

# With files, gh makes a draft, uploads them and publishes it only then, so nobody finds half a release.
gh release create $tag @files --repo $Repository --target $commit --title $version --generate-notes --prerelease
if ($LASTEXITCODE -ne 0) {
    $workflows = git -C $PSScriptRoot diff-tree --no-commit-id --name-only -r $commit -- ':/.github/workflows'
    throw "Version $version was not published." + ($workflows ?
        " Its commit changes a workflow, for which GitHub may refuse the token of a job: the next commit's release has the same changes." : '')
}

Write-Host "Published version $version of $commit."
