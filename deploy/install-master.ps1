#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs, upgrades or removes an AgentSwarm master node on Windows: NATS and the master, as services.

.DESCRIPTION
    Run as administrator. The first run installs the NATS server (winget package NATSAuthors.NATSServer),
    registers it and the master as Windows services, writes a settings file and starts both.
    Later runs upgrade the programs and keep the data and the settings. -Uninstall removes the services
    and the programs; the data and the settings stay unless -RemoveData is given as well.

    What goes where:
      <InstallRoot>\NATS, <InstallRoot>\Master   the programs, replaced on every upgrade
      <InstallRoot>\Cli                          the agentswarm command, on the machine's PATH, with the worker it installs
      <InstallRoot>\Updater                      replaces the master and the command by a newer release, as a service with the
                                                 system's rights that the master may start but not tell what to install
      <DataRoot>\NATS                            NATS configuration and JetStream storage; access\ has who NATS lets in, which the
                                                 master writes
      <DataRoot>\Master\appsettings.json         the master's settings of this installation;
                                                 readable only by the service and administrators
      <DataRoot>\Master\data                     the master's database, the catalog with it; copies from before updates are in ..\backup
      <DataRoot>\Updater                         how far an update has come
      %ProgramData%\AgentSwarm\Access\api-key    the key of the master's API and MCP server, made by the master; readable by the
                                                 service, administrators and the people the installer was run for
      %ProgramData%\AgentSwarm\Access\nats-components.key   the key the agentswarm command publishes components with, likewise

    Everything under <DataRoot> is closed to other users of the machine; to look at the database or the logs, be an administrator.

    NATS and the master listen on localhost only: workers on other machines reach them through the master's tunnels, which
    `agentswarm worker add` sets up. NATS lets in only who has a key: the master, the agentswarm command, and the workers whose key
    `agentswarm worker add` has given to the master.

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-master.ps1
#>
[CmdletBinding()]
param(
    # The master's build, as deploy/publish.ps1 writes it.
    [string]$Source = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'master'),

    # The agentswarm command's build, from the same place.
    [string]$CliSource = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'cli'),

    # The updater's build, from the same place.
    [string]$UpdaterSource = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'updater'),

    [string]$InstallRoot = (Join-Path $env:ProgramFiles 'AgentSwarm'),

    [string]$DataRoot = (Join-Path $env:ProgramData 'AgentSwarm'),

    # Address the master answers on; the installer waits for its health check there.
    [string]$Url = 'http://localhost:5080',

    # Who may use the master besides administrators, by reading its key; running the installer again with another name adds one.
    [string]$User = [Security.Principal.WindowsIdentity]::GetCurrent().Name,

    [switch]$Uninstall,

    # With -Uninstall: remove the data and the settings too.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'

$natsService = 'AgentSwarm-NATS'
$masterService = 'AgentSwarm-Master'
$natsProgram = Join-Path $InstallRoot 'NATS'
$masterProgram = Join-Path $InstallRoot 'Master'
$cliProgram = Join-Path $InstallRoot 'Cli'
$updaterService = 'AgentSwarm-Updater'
$updaterProgram = Join-Path $InstallRoot 'Updater'
$updaterData = Join-Path $DataRoot 'Updater'
$natsData = Join-Path $DataRoot 'NATS'
$masterData = Join-Path $DataRoot 'Master'
$settings = Join-Path $masterData 'appsettings.json'
# Whatever the data root: the command and the panel in Herdr look here.
$access = Join-Path $env:ProgramData 'AgentSwarm' 'Access'
# The source the service's log entries carry in the Application event log; only an administrator can create it.
$eventSource = 'AgentSwarm.Master'

. (Join-Path $PSScriptRoot 'NodeSetup.ps1')

if ((Get-Service -Name $updaterService -ErrorAction SilentlyContinue).Status -eq 'Running') {
    throw 'The master is being updated; wait for that to end.'
}

# What an update puts beside the programs until it is through.
$leftovers = @($masterProgram, $cliProgram | ForEach-Object { "$_.new"; "$_.old"; "$_.failed" })

if ($Uninstall) {
    Remove-NodeService $updaterService
    Remove-NodeService $masterService
    Remove-NodeService $natsService
    Remove-Folders (@($masterProgram, $natsProgram, $cliProgram, $updaterProgram, $updaterData) + $leftovers)
    Remove-MachinePath $cliProgram
    Remove-EventSource $eventSource

    if ((Test-Path $InstallRoot) -and -not (Get-ChildItem $InstallRoot)) {
        Remove-Item $InstallRoot
    }

    if ($RemoveData) {
        Remove-Folders @($masterData, $natsData, $access)

        Write-Host 'The master is removed, with its data and settings.'
    }
    else {
        Write-Host "The master is removed; its data and settings stay in $DataRoot."
    }

    return
}

if (-not (Test-Path (Join-Path $Source 'AgentSwarm.Master.exe'))) {
    throw "No master build in '$Source'. Run deploy/publish.ps1 first, or point -Source at a build."
}

if (-not (Test-Path (Join-Path $CliSource 'agentswarm.exe'))) {
    throw "No agentswarm command in '$CliSource'. Run deploy/publish.ps1 first, or point -CliSource at a build."
}

if (-not (Test-Path (Join-Path $UpdaterSource 'AgentSwarm.Updater.exe'))) {
    throw "No updater in '$UpdaterSource'. Run deploy/publish.ps1 first, or point -UpdaterSource at a build."
}

$userSid = Get-AccountSid $User

# NATS: the winget package, copied into the program folder so that the service does not move with winget.
$nats = Find-WingetProgram 'nats-server.exe'
if ($null -eq $nats) {
    Install-WingetPackage 'NATSAuthors.NATSServer'
    $nats = Find-WingetProgram 'nats-server.exe'
    if ($null -eq $nats) {
        throw 'winget installed the NATS server, but nats-server.exe was not found.'
    }
}

# Stopping NATS stops the services that depend on it, a worker on this machine among them: note the running ones
# to start them again once the master is back.
$dependents = @(Get-Service -Name $natsService -ErrorAction SilentlyContinue | ForEach-Object DependentServices |
    Where-Object { $_.Status -eq 'Running' -and $_.Name -ne $masterService } | ForEach-Object Name)

Stop-NodeService $masterService
Stop-NodeService $natsService

New-Item -ItemType Directory -Force -Path $natsProgram | Out-Null
Copy-Item $nats (Join-Path $natsProgram 'nats-server.exe') -Force
New-Item -ItemType Directory -Force -Path $natsData | Out-Null
$natsConfig = Join-Path $natsData 'nats.conf'
$store = (Join-Path $natsData 'jetstream').Replace('\', '/')
$natsLog = (Join-Path $natsData 'nats.log').Replace('\', '/')
@"
# Written by install-master.ps1; replaced on every install.
listen: 127.0.0.1:4222
jetstream {
  store_dir: "$store"
}
# As a service NATS would log to the event log, whose source its account cannot create; a file it can write.
log_file: "$natsLog"
logfile_size_limit: 10MB
logfile_max_num: 5
# Who may connect, and what they may do; written by the master.
include 'access/access.conf'
"@ | Set-Content -Path $natsConfig -Encoding utf8NoBOM
Set-NodeService $natsService 'AgentSwarm NATS' "`"$(Join-Path $natsProgram 'nats-server.exe')`" --config `"$natsConfig`"" 'The NATS server with JetStream that carries the AgentSwarm messages.'
Grant-ServiceAccess $natsData $natsService
# Of NATS' files the master may change this folder's alone.
$natsAccess = Join-Path $natsData 'access'

# The master: the program replaced, the settings written only once.
Copy-Program $Source $masterProgram
New-Item -ItemType Directory -Force -Path (Join-Path $masterData 'data') | Out-Null
Set-EventSource $eventSource

if (-not (Test-Path $settings)) {
    @{
        Master = @{
            DatabasePath = (Join-Path $masterData 'data' 'master.db')
            NatsUrl = 'nats://127.0.0.1:4222'
            Releases = @{ Source = '' }
        }
    } | ConvertTo-Json -Depth 5 | Set-Content -Path $settings -Encoding utf8NoBOM
    Write-Host "Wrote the settings: $settings"
}

Set-NodeService $masterService 'AgentSwarm Master' "`"$(Join-Path $masterProgram 'AgentSwarm.Master.exe')`"" 'Schedules AgentSwarm tasks onto workers and serves the API.' @($natsService)
Grant-ServiceAccess (Join-Path $masterData 'data') $masterService
Protect-Secret $settings $masterService
Set-KeyFolder $access $masterService $userSid
Grant-ServiceAccess $natsAccess $masterService
$natsSettings = @{
    Master__NatsAccess__File = (Join-Path $natsAccess 'access.conf')
    Master__NatsAccess__ComponentsKeyPath = (Join-Path $access 'nats-components.key')
}
Set-NodeSettingsVariable $masterService $settings (@{
    Master__Releases__StatusPath = (Join-Path $updaterData 'status.json')
    Master__ApiKeyPath = (Join-Path $access 'api-key')
} + $natsSettings)

# NATS starts before the master, so it has to know the master's key by then.
Invoke-WithEnvironment ($natsSettings + @{ AGENTSWARM_CONFIG = $settings }) {
    & (Join-Path $masterProgram 'AgentSwarm.Master.exe') nats-access
    if ($LASTEXITCODE -ne 0) { throw "The keys for NATS could not be made (exit code $LASTEXITCODE)." }
}

$problems = & (Join-Path $natsProgram 'nats-server.exe') -t --config $natsConfig 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) {
    throw "NATS would not start with $natsConfig, so it and the master stay off: $problems"
}

# The updater; its folder is closed to others, as it writes there with the system's rights.
Copy-Program $UpdaterSource $updaterProgram
New-Item -ItemType Directory -Force -Path $updaterData | Out-Null
Protect-Secret $updaterData $masterService
Set-OnDemandService $updaterService 'AgentSwarm Updater' "`"$(Join-Path $updaterProgram 'AgentSwarm.Updater.exe')`" --InstallRoot `"$InstallRoot`" --DataRoot `"$DataRoot`" --Url $Url" 'Installs a newer release of the AgentSwarm master; runs only while it does.' $masterService

# Tasks, reports and messages are nobody else's business either, an agent's of a worker on this machine least of all. The services keep
# the rights they were given on their folders.
Grant-ServiceRead $masterData $masterService
foreach ($root in @($DataRoot, (Split-Path $access)) | Select-Object -Unique) {
    Protect-Root $root @("NT SERVICE\$natsService", "NT SERVICE\$masterService", "*$userSid")
}

Start-Service $natsService
Start-Service $masterService

Wait-Until { (Invoke-WebRequest -Uri "$Url/health" -UseBasicParsing -TimeoutSec 5).Content -eq 'Healthy' } 60 `
    "The master did not answer $Url/health within a minute; see the Application event log."

Copy-Program $CliSource $cliProgram
Remove-Folders $leftovers
Add-MachinePath $cliProgram

foreach ($dependent in $dependents) {
    Start-Service $dependent
    Write-Host "Started $dependent again, which stopping NATS had stopped."
}

Write-Host "The master $(Get-ProgramVersion (Join-Path $masterProgram 'AgentSwarm.Master.exe')) is running: $Url/ (settings: $settings)."
Write-Host "$User may use it, with the key in $access."
Write-Host 'NATS lets in only workers whose key the master has; for one that does not come online: agentswarm worker add user@host.'
Write-Host 'The panel in Herdr has to know the key too: agentswarm dashboard install, in a new terminal, without administrator rights.'
Write-Host 'What it works on, in a new terminal: agentswarm forge add <name>, then agentswarm repository add.'
Write-Host 'Workers on other machines: agentswarm worker add user@host, in a new terminal, without administrator rights.'
