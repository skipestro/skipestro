#Requires -Version 7.0
<#
.SYNOPSIS
    Installs the agentswarm command for the person who runs this, without administrator rights.

.DESCRIPTION
    Copies the command into the person's profile and puts it on their PATH. Everything else is set up with the command
    itself, which also brings itself to newer versions: agentswarm upgrade.

    The build is the one beside this script, as in an unpacked cli.zip of a release, or else the one deploy/publish.ps1 wrote.
    Run again, it replaces the installed command, also while that runs.

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-cli.ps1
#>
[CmdletBinding()]
param(
    # The command's build.
    [string]$Build = ((Test-Path (Join-Path $PSScriptRoot 'agentswarm.exe')) ? $PSScriptRoot : (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'cli')),

    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs' 'AgentSwarm' 'Cli'),

    # Where the command looks for newer versions: the package in Forgejo, or a folder or address with a release.
    [string]$Releases = 'http://localhost:3300/api/packages/Its-my-diy/generic/agentswarm'
)

$ErrorActionPreference = 'Stop'

$program = Join-Path $Build 'agentswarm.exe'
if (-not (Test-Path $program)) {
    throw "No agentswarm command in '$Build'. Run deploy/publish.ps1 first, or point -Build at a build."
}

& $program install --to $InstallRoot --source $Releases
if ($LASTEXITCODE -ne 0) { throw "The command was not installed (exit code $LASTEXITCODE)." }

# Through the registry, where entries such as %USERPROFILE% stay as they are written.
$key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
try {
    $entries = @([string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames') -split ';' | Where-Object { $_ })
    if ($entries -notcontains $InstallRoot) {
        $key.SetValue('Path', (@($entries) + $InstallRoot) -join ';', 'ExpandString')
        # Setting any variable tells running programs, such as the desktop, to read them again.
        [Environment]::SetEnvironmentVariable('AGENTSWARM_PATH_CHANGED', $null, 'User')
        Write-Host "Put $InstallRoot on your PATH; new terminals find the command."
    }
}
finally { $key.Dispose() }

# The machine's PATH comes before the person's.
$first = [Environment]::GetEnvironmentVariable('Path', 'Machine') -split ';' | Where-Object { $_ -and (Test-Path (Join-Path $_ 'agentswarm.exe')) } | Select-Object -First 1
if ($first) {
    Write-Warning "Terminals find the command in $first first, which an older installer of the master put there. Until that is gone, run $(Join-Path $InstallRoot 'agentswarm.exe')."
}
