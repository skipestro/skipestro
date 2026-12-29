#Requires -Version 7.0
<#
.SYNOPSIS
    Builds the nodes into a folder the installers take them from.

.DESCRIPTION
    A self-contained build of the master, of the worker and of the skipestro command for 64-bit Windows, so that a node
    needs no .NET installed. The installers' -Source points at what it writes.
    The command's folder holds the worker's build and installer too, which it sets up workers from, and its own installer.

    All carry the version GitVersion works out for the commit built (GitVersion.yml) as their product version, with
    the commit after a '+'. It needs the full history of the repository, not a shallow clone. With changes that are not
    committed, the version also says when it was built, as in 0.114.0-feat-x.3.wip-20261227-201530.

    The worker's build also goes into the master's as a signed release, which the master updates the workers from, and all
    of it into 'release', which skipestro upgrade --source takes. That takes the key deploy/new-release-key.ps1 makes;
    without it, the master is installed by hand, with install-master.ps1.

    It builds what is in the working folder, or with -Ref a branch, whatever is checked out here.

.EXAMPLE
    pwsh deploy/publish.ps1 -Ref origin/master
#>
[CmdletBinding()]
param(
    # Where the builds go; each node gets a folder of its own inside.
    [string]$Output = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish'),

    # The private key that signs the release.
    [string]$SigningKey = (Join-Path $HOME '.skipestro' 'release-key.pem'),

    # A branch to build in a copy of its own, one of 'origin' as it is there now.
    [string]$Ref
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')

if ($Ref) {
    function Invoke-Git([string[]]$Arguments) {
        git @Arguments
        if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed with exit code $LASTEXITCODE." }
    }

    $branch = $Ref -replace '^origin/'
    if ($branch -ne $Ref) { Invoke-Git @('-C', $root, 'fetch', '--quiet', 'origin', "+refs/heads/${branch}:refs/remotes/$Ref") }
    $full = $branch -ne $Ref ? "refs/remotes/$Ref" : "refs/heads/$Ref"
    $Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
    $SigningKey = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SigningKey)

    # A repository of its own and no worktree: GitVersion goes by the names of branches, and here master may be an old one.
    $copy = Join-Path ([IO.Path]::GetTempPath()) "skipestro-build-$([guid]::NewGuid().ToString('n'))"
    # Compilers that stay would hold the copy's files.
    $kept = @{ MSBUILDDISABLENODEREUSE = $env:MSBUILDDISABLENODEREUSE; UseSharedCompilation = $env:UseSharedCompilation }
    try {
        Invoke-Git @('init', '--quiet', $copy)
        Invoke-Git @('-C', $copy, 'fetch', '--quiet', '--no-tags', "$root", "+${full}:refs/remotes/origin/$branch")
        Invoke-Git @('-C', $copy, 'checkout', '--quiet', '-B', $branch, '--no-track', "refs/remotes/origin/$branch")
        # What its version is counted from.
        if ($branch -ne 'master') {
            Invoke-Git @('-C', $copy, 'fetch', '--quiet', '--no-tags', "$root", '+refs/remotes/origin/master:refs/heads/master')
        }
        $env:MSBUILDDISABLENODEREUSE = '1'
        $env:UseSharedCompilation = 'false'
        # The branch's own script, as its installers go with its build.
        & (Join-Path $copy 'deploy' 'publish.ps1') -Output $Output -SigningKey $SigningKey
    }
    finally {
        foreach ($name in $kept.Keys) { Set-Item "env:$name" $kept[$name] }
        if (Test-Path $copy) { Remove-Item $copy -Recurse -Force }
    }

    return
}

. (Join-Path $PSScriptRoot 'BuildVersion.ps1')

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

$changes = git -C $root status --porcelain
if ($LASTEXITCODE -ne 0) {
    throw "git status failed with exit code $LASTEXITCODE."
}

$version = Get-BuildVersion ($gitVersion | Out-String | ConvertFrom-Json) ([bool]$changes) ([DateTime]::UtcNow)
Write-Host "Building version $version."

foreach ($node in @('Master', 'Worker', 'Cli')) {
    $target = Join-Path $Output $node.ToLowerInvariant()
    if (Test-Path $target) {
        Remove-Item $target -Recurse -Force
    }

    dotnet publish (Join-Path $root 'src' "Skipestro.$node") --configuration Release --runtime win-x64 --self-contained --output $target "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish of the $node failed with exit code $LASTEXITCODE."
    }

    Write-Host "$node built into $(Resolve-Path $target)."
}

$cli = Join-Path $Output 'cli'
Copy-Item (Join-Path $Output 'worker') (Join-Path $cli 'worker') -Recurse
Copy-Item (Join-Path $PSScriptRoot 'install-herdr-worker.ps1'), (Join-Path $PSScriptRoot 'install-cli.ps1') $cli

# Writes the manifest of the files in a folder and signs it, the manifest last: a release without one is none yet.
function Write-Release([string]$Folder, [string[]]$Files) {
    $manifest = [ordered]@{
        version = $version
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
$publicKey = Join-Path $root 'src' 'Skipestro.Messaging' 'release-key.pub.pem'
if ((Test-Path $SigningKey) -and (Test-Path $publicKey)) {
    $forWorkers = Join-Path $Output 'master' 'release'
    New-Item -ItemType Directory -Path $forWorkers, $release | Out-Null
    Compress-Build 'worker' (Join-Path $forWorkers 'worker.zip')
    Write-Release $forWorkers @('worker.zip')

    Compress-Build 'master' (Join-Path $release 'master.zip')
    Compress-Build 'cli' (Join-Path $release 'cli.zip')
    Write-Release $release @('master.zip', 'cli.zip')
    Write-Host "Signed the release: $(Resolve-Path $release)."
}
else {
    Write-Warning "Not signed, so skipestro upgrade does not take it, nor do workers: it takes $SigningKey and $publicKey, which deploy/new-release-key.ps1 makes."
}

Write-Host "Version $version built into $(Resolve-Path $Output)."
