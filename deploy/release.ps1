#Requires -Version 7.0
<#
.SYNOPSIS
    Publishes master as a release to the packages of Forgejo.

.DESCRIPTION
    Runs all tests, builds and signs with publish.ps1, and uploads the files of the release as the generic package
    'skipestro': once under its version, which is never changed again, and once as 'latest', where
    skipestro upgrade finds it and an installed master looks for newer versions to tell of (Master:Releases:Source).

    Only what is on master of 'origin' is released. Run again after a failure, it goes on: an upload that was cut off is
    made anew, a version that is complete is left alone and only 'latest' is brought to it.

    It takes the key publish.ps1 signs with, and a token of Forgejo that may write packages.

.EXAMPLE
    pwsh deploy/release.ps1 -Url https://forge.example -Owner acme
#>
[CmdletBinding()]
param(
    # Where Forgejo is.
    [Parameter(Mandatory)]
    [string]$Url,

    # The user or organization the package belongs to.
    [Parameter(Mandatory)]
    [string]$Owner,

    # Holds the token, and nothing else.
    [string]$TokenFile = (Join-Path $HOME '.skipestro' 'forgejo-token'),

    # The private key that signs the release.
    [string]$SigningKey = (Join-Path $HOME '.skipestro' 'release-key.pem')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$package = "$($Url.TrimEnd('/'))/api/packages/$Owner/generic/skipestro"
$manifestName = 'manifest.json'
$signatureName = 'manifest.json.sig'

function Invoke-Native([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program $($Arguments -join ' ') failed with exit code $LASTEXITCODE." }
}

# Answers with the response, whose status is one of those expected.
function Invoke-Package([string]$Method, [string]$Path, [int[]]$Expected, [string]$InFile) {
    $request = @{ Method = $Method; Uri = "$package/$Path"; Headers = @{ Authorization = "token $token" }; SkipHttpErrorCheck = $true }
    if ($InFile) { $request.InFile = $InFile }
    $response = Invoke-WebRequest @request
    if ($response.StatusCode -notin $Expected) {
        $hint = $response.StatusCode -in 401, 403 ? " The token in $TokenFile has to be allowed to write packages of $Owner." : ''
        throw "Forgejo answered $Method $package/$Path with $($response.StatusCode).$hint"
    }

    $response
}

# The manifest of a version that is complete, as text; null if there is none.
function Get-Manifest([string]$Version) {
    $response = Invoke-Package GET "$Version/$manifestName" 200, 404
    if ($response.StatusCode -eq 200) { [Text.Encoding]::UTF8.GetString($response.RawContentStream.ToArray()) }
}

# Uploads the files of a release, the manifest last: a release without one is none yet.
function Send-Release([string]$Folder, [string]$Version, [switch]$Replace) {
    if ($Replace) {
        # First of all, so that nobody finds the old manifest beside new files. Forgejo overwrites no file.
        foreach ($name in $manifestName, $signatureName) { Invoke-Package DELETE "$Version/$name" 204, 404 | Out-Null }
    }

    foreach ($name in @(Get-ReleaseFiles $Folder) + $signatureName + $manifestName) {
        Write-Host "Uploading $Version/$name."
        if ($Replace) { Invoke-Package DELETE "$Version/$name" 204, 404 | Out-Null }
        Invoke-Package PUT "$Version/$name" 201 -InFile (Join-Path $Folder $name) | Out-Null
    }
}

function Get-ReleaseFiles([string]$Folder) {
    (Get-Content (Join-Path $Folder $manifestName) -Raw | ConvertFrom-Json).files.name
}

# Fetches a release as a master does, without a token, and compares its files with the manifest.
function Receive-Release([string]$Version, [string]$Folder) {
    foreach ($name in $manifestName, $signatureName) { Invoke-WebRequest "$package/$Version/$name" -OutFile (Join-Path $Folder $name) }
    foreach ($file in (Get-Content (Join-Path $Folder $manifestName) -Raw | ConvertFrom-Json).files) {
        $path = Join-Path $Folder $file.name
        Invoke-WebRequest "$package/$Version/$($file.name)" -OutFile $path
        if ((Get-FileHash $path -Algorithm SHA256).Hash -ne $file.sha256) { throw "$Version/$($file.name) is not the file the manifest names." }
    }
}

foreach ($file in $TokenFile, $SigningKey) {
    if (-not (Test-Path $file -PathType Leaf)) { throw "There is no $file." }
}

$token = (Get-Content $TokenFile -Raw)?.Trim()
if (-not $token) { throw "$TokenFile is empty." }

$download = Join-Path ([IO.Path]::GetTempPath()) "skipestro-release-$([guid]::NewGuid().ToString('n'))"
Push-Location $root
try {
    $branch = git branch --show-current
    if ($branch -ne 'master') { throw "Releases are made of master, not of '$branch'." }
    if (git status --porcelain) { throw 'There are changes that are not committed.' }
    Invoke-Native git @('fetch', '--quiet', 'origin', 'master')
    if ((git rev-parse HEAD) -ne (git rev-parse FETCH_HEAD)) { throw "The local master is not that of 'origin': pull or push first." }

    Invoke-Native dotnet @('tool', 'restore') | Out-Null
    $version = (Invoke-Native dotnet @('tool', 'run', 'dotnet-gitversion', $root, '/output', 'json') | Out-String | ConvertFrom-Json).SemVer
    New-Item -ItemType Directory $download | Out-Null

    $manifest = Get-Manifest $version
    if ($manifest) {
        Write-Host "Version $version is published already."
        if ($manifest -eq (Get-Manifest 'latest')) {
            Write-Host "It is the latest one too, so there is nothing to do."
            return
        }

        $release = Join-Path $download 'version'
        New-Item -ItemType Directory $release | Out-Null
        Receive-Release $version $release
    }
    else {
        # Before the long part: tells whether the token will do, and clears what a cut off upload left.
        Invoke-Package DELETE $version 204, 404 | Out-Null

        Write-Host "Testing version $version."
        Invoke-Native dotnet @('test', '--solution', 'Skipestro.slnx')
        & (Join-Path $PSScriptRoot 'publish.ps1') -SigningKey $SigningKey

        $release = Join-Path $root 'artifacts' 'publish' 'release'
        if (-not (Test-Path (Join-Path $release $signatureName))) { throw 'The build is not signed.' }
        $built = (Get-Content (Join-Path $release $manifestName) -Raw | ConvertFrom-Json).version
        if ($built -ne $version) { throw "Version $built was built instead of ${version}: the repository changed meanwhile." }
        Send-Release $release $version
    }

    Send-Release $release 'latest' -Replace

    $received = Join-Path $download 'latest'
    New-Item -ItemType Directory $received | Out-Null
    Receive-Release 'latest' $received
    if ((Get-FileHash (Join-Path $received $manifestName)).Hash -ne (Get-FileHash (Join-Path $release $manifestName)).Hash) {
        throw "$package/latest is not version $version."
    }

    Write-Host "Published version $version. Masters find it at $package/latest."
}
finally {
    Pop-Location
    if (Test-Path $download) { Remove-Item $download -Recurse -Force }
}
