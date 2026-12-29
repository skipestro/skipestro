#Requires -Version 7.0
<#
.SYNOPSIS
    Installs the skipestro command for the person who runs this, without administrator rights.

.DESCRIPTION
    Copies the command into the person's profile and puts it on their PATH. Everything else is set up with the command
    itself, which also brings itself to newer versions: skipestro upgrade.

    The build is the one beside this script, as in an unpacked cli.zip of a release, or else the one deploy/publish.ps1 wrote.
    Run again, it replaces the installed command, also while that runs.

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-cli.ps1
#>
[CmdletBinding()]
param(
    # The command's build.
    [string]$Build = ((Test-Path (Join-Path $PSScriptRoot 'skipestro.exe')) ? $PSScriptRoot : (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'cli')),

    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs' 'Skipestro' 'Cli'),

    # Where the command looks for newer versions: the package in Forgejo, or a folder or address with a release. By default
    # where it did before, else that package.
    [string]$Releases
)

$ErrorActionPreference = 'Stop'

$program = Join-Path $Build 'skipestro.exe'
if (-not (Test-Path $program)) {
    throw "No skipestro command in '$Build'. Run deploy/publish.ps1 first, or point -Build at a build."
}

if (-not $Releases -and -not (Test-Path (Join-Path $HOME '.skipestro' 'cli.json'))) {
    $Releases = 'http://localhost:3300/api/packages/Its-my-diy/generic/skipestro'
}

& $program install --to $InstallRoot @($Releases ? @('--source', $Releases) : @())
if ($LASTEXITCODE -ne 0) { throw "The command was not installed (exit code $LASTEXITCODE)." }

# Through the registry, where entries such as %USERPROFILE% stay as they are written.
$key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
try {
    $entries = @([string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames') -split ';' | Where-Object { $_ })
    if ($entries -notcontains $InstallRoot) {
        $key.SetValue('Path', (@($entries) + $InstallRoot) -join ';', 'ExpandString')
        # Setting any variable tells running programs, such as the desktop, to read them again.
        [Environment]::SetEnvironmentVariable('SKIPESTRO_PATH_CHANGED', $null, 'User')
        Write-Host 'Open a new terminal to use the command.'
    }
}
finally { $key.Dispose() }
