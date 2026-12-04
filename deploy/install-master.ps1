#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs, upgrades or removes an AgentSwarm master node on Windows: NATS and the master, as services.

.DESCRIPTION
    Run as administrator. The first run installs the NATS server (winget package NATSAuthors.NATSServer),
    registers it and the master as Windows services, writes a settings file to fill in and starts both.
    Later runs upgrade the programs and keep the data and the settings. -Uninstall removes the services
    and the programs; the data and the settings stay unless -RemoveData is given as well.

    What goes where:
      <InstallRoot>\NATS, <InstallRoot>\Master   the programs, replaced on every upgrade
      <DataRoot>\NATS                            NATS configuration and JetStream storage
      <DataRoot>\Master\appsettings.json         the master's settings: catalog, forges, the bot's token;
                                                 readable only by the service and administrators
      <DataRoot>\Master\data                     the master's database

    NATS and the master listen on localhost only: workers run on the same machine until NATS has TLS and
    per-worker credentials.

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-master.ps1
#>
[CmdletBinding()]
param(
    # The master's build, as deploy/publish.ps1 writes it.
    [string]$Source = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'master'),

    [string]$InstallRoot = (Join-Path $env:ProgramFiles 'AgentSwarm'),

    [string]$DataRoot = (Join-Path $env:ProgramData 'AgentSwarm'),

    # Address the master answers on; the installer waits for its health check there.
    [string]$Url = 'http://localhost:5080',

    [switch]$Uninstall,

    # With -Uninstall: remove the data and the settings too.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'

$natsService = 'AgentSwarm-NATS'
$masterService = 'AgentSwarm-Master'
$natsProgram = Join-Path $InstallRoot 'NATS'
$masterProgram = Join-Path $InstallRoot 'Master'
$natsData = Join-Path $DataRoot 'NATS'
$masterData = Join-Path $DataRoot 'Master'
$settings = Join-Path $masterData 'appsettings.json'
# The source the service's log entries carry in the Application event log; only an administrator can create it.
$eventSource = 'AgentSwarm.Master'

function Remove-NodeService([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $service) {
        return
    }

    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }

    sc.exe delete $Name | Out-Null
    Write-Host "Removed the service $Name."
}

function Stop-NodeService([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
}

# Registers the service, or points an existing one at the given command; it runs as its own virtual account.
function Set-NodeService([string]$Name, [string]$DisplayName, [string]$Command, [string]$Description, [string[]]$DependsOn = @()) {
    if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) {
        New-Service -Name $Name -DisplayName $DisplayName -BinaryPathName $Command -StartupType Automatic -DependsOn $DependsOn | Out-Null
        Write-Host "Registered the service $Name."
    }
    else {
        sc.exe config $Name binPath= $Command start= auto | Out-Null
    }

    sc.exe config $Name obj= "NT SERVICE\$Name" | Out-Null
    sc.exe description $Name $Description | Out-Null
    # Restart after a crash: in 10 s, then every minute.
    sc.exe failure $Name reset= 86400 actions= restart/10000/restart/60000/restart/60000 | Out-Null
}

function Invoke-Icacls {
    icacls @args /Q | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "icacls $($args -join ' ') failed with exit code $LASTEXITCODE."
    }
}

# Lets the service's account change a folder it writes to. Its virtual account exists once the service does.
function Grant-ServiceAccess([string]$Path, [string]$Service) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    Invoke-Icacls $Path /grant "NT SERVICE\${Service}:(OI)(CI)M"
}

# Leaves the file readable only by the service, SYSTEM and administrators: it holds the forge token.
function Protect-Settings([string]$Path, [string]$Service) {
    Invoke-Icacls $Path /inheritance:r /grant:r "NT SERVICE\${Service}:R" '*S-1-5-18:F' '*S-1-5-32-544:F'
}

function Find-NatsServer {
    $command = Get-Command nats-server -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    # winget puts portable programs here; a new install is not on this session's PATH yet.
    foreach ($folder in @((Join-Path $env:ProgramFiles 'WinGet'), (Join-Path $env:LOCALAPPDATA 'Microsoft' 'WinGet'))) {
        $found = Get-ChildItem -Path $folder -Recurse -Filter 'nats-server.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $found) {
            return $found.FullName
        }
    }

    return $null
}

if ($Uninstall) {
    Remove-NodeService $masterService
    Remove-NodeService $natsService
    foreach ($folder in @($masterProgram, $natsProgram)) {
        if (Test-Path $folder) {
            Remove-Item $folder -Recurse -Force
        }
    }

    if ([Diagnostics.EventLog]::SourceExists($eventSource)) {
        [Diagnostics.EventLog]::DeleteEventSource($eventSource)
    }

    if ((Test-Path $InstallRoot) -and -not (Get-ChildItem $InstallRoot)) {
        Remove-Item $InstallRoot
    }

    if ($RemoveData) {
        foreach ($folder in @($masterData, $natsData)) {
            if (Test-Path $folder) {
                Remove-Item $folder -Recurse -Force
            }
        }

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

# NATS: the winget package, copied into the program folder so that the service does not move with winget.
$nats = Find-NatsServer
if ($null -eq $nats) {
    winget install --id NATSAuthors.NATSServer --exact --scope machine --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
    if ($LASTEXITCODE -ne 0) {
        throw "winget could not install the NATS server (exit code $LASTEXITCODE)."
    }

    $nats = Find-NatsServer
    if ($null -eq $nats) {
        throw 'winget installed the NATS server, but nats-server.exe was not found.'
    }
}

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
http: 127.0.0.1:8222
jetstream {
  store_dir: "$store"
}
# As a service NATS would log to the event log, whose source its account cannot create; a file it can write.
log_file: "$natsLog"
logfile_size_limit: 10MB
logfile_max_num: 5
"@ | Set-Content -Path $natsConfig -Encoding utf8NoBOM
Set-NodeService $natsService 'AgentSwarm NATS' "`"$(Join-Path $natsProgram 'nats-server.exe')`" --config `"$natsConfig`"" 'The NATS server with JetStream that carries the AgentSwarm messages.'
Grant-ServiceAccess $natsData $natsService

# The master: the program replaced, the settings written only once.
New-Item -ItemType Directory -Force -Path $masterProgram | Out-Null
robocopy $Source $masterProgram /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "Copying the master failed (robocopy exit code $LASTEXITCODE)."
}

New-Item -ItemType Directory -Force -Path (Join-Path $masterData 'data') | Out-Null
if (-not [Diagnostics.EventLog]::SourceExists($eventSource)) {
    [Diagnostics.EventLog]::CreateEventSource($eventSource, 'Application')
}

if (-not (Test-Path $settings)) {
    @{
        Master = @{
            DatabasePath = (Join-Path $masterData 'data' 'master.db')
            NatsUrl = 'nats://127.0.0.1:4222'
            Repositories = @{}
            Workspaces = @{}
            Forges = @{}
        }
    } | ConvertTo-Json -Depth 5 | Set-Content -Path $settings -Encoding utf8NoBOM
    Write-Host "Wrote the settings to fill in: $settings"
}

Set-NodeService $masterService 'AgentSwarm Master' "`"$(Join-Path $masterProgram 'AgentSwarm.Master.exe')`"" 'Schedules AgentSwarm tasks onto workers and serves the web UI.' @($natsService)
Grant-ServiceAccess (Join-Path $masterData 'data') $masterService
Protect-Settings $settings $masterService
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$masterService" -Name Environment -Type MultiString -Value @("AGENTSWARM_CONFIG=$settings")

Start-Service $natsService
Start-Service $masterService

$deadline = (Get-Date).AddSeconds(60)
while ($true) {
    try {
        if ((Invoke-WebRequest -Uri "$Url/health" -UseBasicParsing -TimeoutSec 5).Content -eq 'Healthy') {
            break
        }
    }
    catch {
        # Not up yet.
    }

    if ((Get-Date) -gt $deadline) {
        throw "The master did not answer $Url/health within a minute; see the Application event log."
    }

    Start-Sleep -Seconds 1
}

Write-Host "The master is running: $Url/ (settings: $settings)."
