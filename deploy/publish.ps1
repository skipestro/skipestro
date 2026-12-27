#Requires -Version 7.0
<#
.SYNOPSIS
    Builds the nodes into a folder the installers take them from.

.DESCRIPTION
    A self-contained build of the master, of the worker and of the agentswarm command for 64-bit Windows, so that a node
    needs no .NET installed. The installers' -Source points at what it writes.
    The command's folder holds the worker's build and installer too, which it sets up workers from, and its own installer.

    All carry the version GitVersion works out for the commit built (GitVersion.yml) as their product version, with
    the commit after a '+'. It needs the full history of the repository, not a shallow clone.

    The worker's build also goes into the master's as a signed release, which the master updates the workers from, and all
    of it into 'release', which an installed master updates itself from (Master:Releases:Source). That takes the key
    deploy/new-release-key.ps1 makes; without it, everything is upgraded by hand.
#>
[CmdletBinding()]
param(
    # Where the builds go; each node gets a folder of its own inside.
    [string]$Output = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish'),

    # The private key that signs the release.
    [string]$SigningKey = (Join-Path $HOME '.agentswarm' 'release-key.pem')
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

foreach ($node in @('Master', 'Worker', 'Cli')) {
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

# A single file, so that it can put its next version in its own place.
$updater = Join-Path $Output 'updater'
if (Test-Path $updater) { Remove-Item $updater -Recurse -Force }
dotnet publish (Join-Path $root 'src' 'AgentSwarm.Updater') --configuration Release --runtime win-x64 --self-contained --output $updater "-p:Version=$($version.SemVer)" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish of the updater failed with exit code $LASTEXITCODE."
}

$cli = Join-Path $Output 'cli'
Copy-Item (Join-Path $Output 'worker') (Join-Path $cli 'worker') -Recurse
Copy-Item (Join-Path $PSScriptRoot 'install-herdr-worker.ps1'), (Join-Path $PSScriptRoot 'install-cli.ps1') $cli

# Writes the manifest of the files in a folder and signs it, the manifest last: a release without one is none yet.
function Write-Release([string]$Folder, [string[]]$Files) {
    $manifest = [ordered]@{
        version = $version.SemVer
        files = @($Files | ForEach-Object {
            $file = Join-Path $Folder $_
            [ordered]@{ name = $_; sha256 = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant(); size = (Get-Item $file).Length }
        })
    } | ConvertTo-Json -Depth 5
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($manifest)
    $private = [Security.Cryptography.ECDsa]::Create()
    $public = [Security.Cryptography.ECDsa]::Create()
    try {
        $private.ImportFromPem((Get-Content $SigningKey -Raw))
        $public.ImportFromPem((Get-Content $publicKey -Raw))
        $signature = $private.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256)
        if (-not $public.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256)) {
            throw "$SigningKey is not the private half of $publicKey, which the builds trust."
        }
    }
    finally {
        $private.Dispose()
        $public.Dispose()
    }

    Set-Content -Path (Join-Path $Folder 'manifest.json.sig') -Value ([Convert]::ToBase64String($signature)) -Encoding ascii
    [IO.File]::WriteAllBytes((Join-Path $Folder 'manifest.json'), $bytes)
}

function Compress-Build([string]$Build, [string]$Archive) {
    [IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path (Join-Path $Output $Build)), [IO.Path]::GetFullPath($Archive))
}

$release = Join-Path $Output 'release'
if (Test-Path $release) { Remove-Item $release -Recurse -Force }
$publicKey = Join-Path $root 'src' 'AgentSwarm.Messaging' 'release-key.pub.pem'
if ((Test-Path $SigningKey) -and (Test-Path $publicKey)) {
    $forWorkers = Join-Path $Output 'master' 'release'
    New-Item -ItemType Directory -Path $forWorkers, $release | Out-Null
    Compress-Build 'worker' (Join-Path $forWorkers 'worker.zip')
    Write-Release $forWorkers @('worker.zip')

    Compress-Build 'master' (Join-Path $release 'master.zip')
    Compress-Build 'cli' (Join-Path $release 'cli.zip')
    Copy-Item (Join-Path $updater 'AgentSwarm.Updater.exe') $release
    Write-Release $release @('master.zip', 'cli.zip', 'AgentSwarm.Updater.exe')
    Write-Host "Signed the release: $(Resolve-Path $release)."
}
else {
    Write-Warning "Not signed, so neither the master nor its workers can be updated from it: it takes $SigningKey and $publicKey, which deploy/new-release-key.ps1 makes."
}

Write-Host "Version $($version.SemVer) built into $(Resolve-Path $Output)."
