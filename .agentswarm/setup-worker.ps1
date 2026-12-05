#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Prepares a worker machine for this repository: what needs administrator rights, beyond the worker itself.

.DESCRIPTION
    Installs the .NET SDK, PowerShell 7, Docker Desktop and uv for the whole machine, where the worker service finds
    them, and puts the worker service's account in docker-users so that the agent can run the tests that start
    containers. Run it once per worker, and again whenever it changes: what is there already is left alone. Then
    restart the worker service, which takes up its new group membership only when it starts.

    What needs no administrator rights is done by .agentswarm/hooks/provision-worker.ps1 before the first task.
    A WinGet configuration would say the same declaratively, but `winget configure` does not run on every machine
    yet.

.EXAMPLE
    pwsh .agentswarm/setup-worker.ps1
    Restart-Service AgentSwarm-Worker
#>
param(
    # The worker service whose account gets access to Docker.
    [string]$Service = 'AgentSwarm-Worker'
)

$ErrorActionPreference = 'Stop'

# Machine-wide, so that a service sees them; --exact keeps winget from picking a look-alike.
$packages = [ordered]@{
    'Microsoft.DotNet.SDK.10' = '.NET SDK'
    'Microsoft.PowerShell'    = 'PowerShell 7'
    'Docker.DockerDesktop'    = 'Docker Desktop'
    'astral-sh.uv'            = 'uv'
}
foreach ($id in $packages.Keys) {
    winget list --id $id --exact --source winget --accept-source-agreements --disable-interactivity *> $null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "$($packages[$id]) is installed."
        continue
    }

    Write-Host "Installing $($packages[$id]) for the machine..."
    winget install --id $id --exact --source winget --scope machine --silent --disable-interactivity `
        --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) {
        throw "winget could not install $id (exit code $LASTEXITCODE)."
    }
}

# winget reaches a portable program such as uv through a symbolic link in WinGet\Links, which the worker's virtual
# account fails to start ("No application is associated with the specified file"). The package's own folder goes
# first on the machine's PATH instead; its name stays the same when winget upgrades the package.
$uvLink = Join-Path $env:ProgramFiles 'WinGet\Links\uv.exe'
if ((Get-Item $uvLink -ErrorAction SilentlyContinue).LinkType -eq 'SymbolicLink') {
    $uvFolder = Split-Path (Get-Item $uvLink).Target
    $machinePath = [Environment]::GetEnvironmentVariable('PATH', 'Machine') -split ';' | Where-Object { $_ }
    if ($machinePath -notcontains $uvFolder) {
        [Environment]::SetEnvironmentVariable('PATH', (@($uvFolder) + $machinePath) -join ';', 'Machine')
        Write-Host "Put $uvFolder first on the machine's PATH."
    }
    else {
        Write-Host "$uvFolder is on the machine's PATH."
    }
}

$account = "NT SERVICE\$Service"
if (Get-LocalGroupMember -Group docker-users -ErrorAction SilentlyContinue | Where-Object Name -eq $account) {
    Write-Host "$account is in docker-users."
}
else {
    Add-LocalGroupMember -Group docker-users -Member $account
    Write-Host "$account is now in docker-users: restart the service ($Service) to let it use Docker."
}
