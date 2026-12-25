#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Prepares a worker machine for this repository: what needs administrator rights, beyond the worker itself.

.DESCRIPTION
    Installs the .NET SDK for the whole machine, where the worker's user finds it. Run it once per worker,
    and again whenever it changes: what is there already is left alone.

    PowerShell 7 and winget, which it needs itself, come from deploy/install-prerequisites.ps1. Docker, for
    the tests that start containers, comes with the worker (deploy/install-herdr-worker.ps1 -Docker).

    What needs no administrator rights is done by .agentswarm/hooks/provision-worker.ps1 before the first task.
    A WinGet configuration would say the same declaratively, but `winget configure` does not run on every machine
    yet.

.EXAMPLE
    pwsh .agentswarm/setup-worker.ps1
#>
$ErrorActionPreference = 'Stop'

$id = 'Microsoft.DotNet.SDK.10'
winget list --id $id --exact --source winget --accept-source-agreements --disable-interactivity *> $null
if ($LASTEXITCODE -eq 0) {
    Write-Host 'The .NET SDK is installed.'
    return
}

# Machine-wide, so that the worker's user sees it; --exact keeps winget from picking a look-alike.
Write-Host 'Installing the .NET SDK for the machine...'
winget install --id $id --exact --source winget --scope machine --silent --disable-interactivity `
    --accept-package-agreements --accept-source-agreements
if ($LASTEXITCODE -ne 0) {
    throw "winget could not install $id (exit code $LASTEXITCODE)."
}
