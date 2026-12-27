#Requires -Version 7
<#
.SYNOPSIS
    Installs, upgrades or removes a worker that runs its sessions in herdr terminals, for one user and without
    administrator rights, on this machine or on another one over SSH.

.DESCRIPTION
    The worker is no service: it belongs to the user whose herdr shows its terminals. The master starts and closes it over
    SSH once `agentswarm worker add` has set that up; else a person does, best in a herdr terminal of its own
    (README.md, "Installing a worker on Windows"). The user needs Git for Windows, PowerShell 7
    and herdr-core (hc).

    With -Target it copies the build and itself to that machine and runs there as the user of the SSH connection,
    which has to work with a key. `agentswarm worker add` runs it so, after it has the master open a tunnel, through
    which that machine reaches NATS and the forge.

    It installs no agent, without which the worker gets no tasks: agents and what else the worker is to have, such as Docker, are
    components, which `agentswarm worker apply` brings.

    What goes where, under %LOCALAPPDATA%\AgentSwarm\Worker of that user:
      versions\          the worker, a folder per version; it fetches newer ones from the master by itself
      current            the version in use
      start.ps1          starts it and changes its version; Ctrl+C closes it
      control.ps1        what the master may do with it over SSH
      appsettings.json   its settings: the repositories and workspaces it takes tasks on, its agents with their credentials
      ssh\               its SSH key, whose public half goes to the forge account it pushes as
      data\              its database, and the agents' configuration for its sessions
      workspaces\        cached clones and the tasks' working copies

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Repositories test-repo

.EXAMPLE
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Uninstall
#>
[CmdletBinding()]
param(
    # Another machine to install on, as ssh takes it (user@host); left out, this one.
    [string]$Target,

    # The worker's build, as deploy/publish.ps1 writes it.
    [string]$Source = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish' 'worker'),

    # The worker's id in the swarm, on the first install; by default the computer's name.
    [string]$WorkerId,

    # The NATS server of the master, on the first install.
    [string]$NatsUrl = 'nats://127.0.0.1:4222',

    # Repositories of the master's catalog the worker takes tasks on, each alone, added to those in the settings.
    [string[]]$Repositories = @(),

    # Workspaces of the catalog it takes tasks on, added likewise.
    [string[]]$Workspaces = @(),

    # Remove the program and the settings, agents' credentials among them; the SSH key, the data and the components stay for the next install.
    [switch]$Uninstall,

    # With -Uninstall: remove the SSH key and the data too, unfinished working copies among them.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$program = 'AgentSwarm.Worker.exe'

# `pwsh <script> -Repositories a,b` passes the list as one string.
$Repositories = @($Repositories -split ',' | Where-Object { $_ })
$Workspaces = @($Workspaces -split ',' | Where-Object { $_ })
if (-not $Uninstall -and -not (Test-Path (Join-Path $Source $program))) {
    throw "No worker build in '$Source'. Run deploy/publish.ps1 first, or point -Source at a build."
}

function Invoke-Remote([string]$Script) {
    # Encoded, so that neither shell on the way takes the quotes apart. Without the two settings, PowerShell
    # writes its messages and progress to stderr as well, as XML.
    $bytes = [Text.Encoding]::Unicode.GetBytes("`$ProgressPreference = 'SilentlyContinue'; `$ErrorActionPreference = 'Stop'; $Script")
    ssh -T -o BatchMode=yes $Target "pwsh -NoProfile -OutputFormat Text -EncodedCommand $([Convert]::ToBase64String($bytes))"
    if ($LASTEXITCODE -ne 0) {
        throw "The installation on $Target failed (exit code $LASTEXITCODE)."
    }
}

if ($Target) {
    $quote = { "'$($args[0] -replace "'", "''")'" }
    $staging = "agentswarm-install-$([Guid]::NewGuid().ToString('N'))"
    $package = Join-Path ([IO.Path]::GetTempPath()) $staging
    New-Item -ItemType Directory -Path $package | Out-Null
    try {
        Copy-Item $PSCommandPath (Join-Path $package 'install.ps1')
        $arguments = ''
        if ($Uninstall) {
            $arguments = "-Uninstall$($RemoveData ? ' -RemoveData' : '')"
        }
        else {
            Compress-Archive -Path (Join-Path $Source '*') -DestinationPath (Join-Path $package 'worker.zip')
            $arguments = "-Source `"`$folder\worker`" -NatsUrl $(& $quote $NatsUrl)"
            if ($WorkerId) { $arguments += " -WorkerId $(& $quote $WorkerId)" }
            if ($Repositories) { $arguments += " -Repositories $(($Repositories | ForEach-Object { & $quote $_ }) -join ',')" }
            if ($Workspaces) { $arguments += " -Workspaces $(($Workspaces | ForEach-Object { & $quote $_ }) -join ',')" }
        }

        Write-Host "Copying to $Target..."
        # By its bare name: the scp of Git for Windows takes no Windows path.
        Push-Location (Split-Path $package)
        try { scp -q -r -o BatchMode=yes $staging "${Target}:$staging" }
        finally { Pop-Location }

        if ($LASTEXITCODE -ne 0) {
            throw "Copying to $Target failed (exit code $LASTEXITCODE)."
        }

        Invoke-Remote @"
`$folder = Join-Path `$HOME '$staging'
try {
    if (Test-Path "`$folder\worker.zip") { Expand-Archive "`$folder\worker.zip" "`$folder\worker" }
    & "`$folder\install.ps1" $arguments
}
finally { Remove-Item `$folder -Recurse -Force }
"@
    }
    finally {
        Remove-Item $package -Recurse -Force
    }

    return
}

$root = Join-Path $env:LOCALAPPDATA 'AgentSwarm' 'Worker'
$versions = Join-Path $root 'versions'
# Where the one version was before there could be several.
$app = Join-Path $root 'app'
$start = Join-Path $root 'start.ps1'
$control = Join-Path $root 'control.ps1'
$settings = Join-Path $root 'appsettings.json'
$sshKey = Join-Path $root 'ssh' 'id_ed25519'

$running = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($program)) -ErrorAction SilentlyContinue |
    Where-Object { ([string]$_.Path).StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw 'The worker is running: close it first, with `agentswarm worker stop` or with Ctrl+C in its terminal.'
}

function Remove-Paths([string[]]$Paths) {
    foreach ($path in $Paths) { if (Test-Path $path) { Remove-Item $path -Recurse -Force } }
}

if ($Uninstall) {
    $programs = @($app, $versions, $start, $control, $settings)
    Remove-Paths ($RemoveData ? @($root) : $programs)
    # Their settings are gone, so the next `agentswarm worker apply` has to install them again.
    foreach ($file in Get-ChildItem (Join-Path $root 'data' 'components' '*' 'installed.json') -ErrorAction SilentlyContinue) {
        $record = Get-Content $file -Raw | ConvertFrom-Json -AsHashtable
        $record.pending = $true
        $record | ConvertTo-Json -Depth 10 | Set-Content -Path $file -Encoding utf8NoBOM
    }

    Write-Host ($RemoveData ? 'The worker is removed, with its settings, SSH key and data.' : "The worker is removed with its settings; its SSH key and data stay in $root.")
    return
}

$version = (Get-Item (Join-Path $Source $program)).VersionInfo.ProductVersion.Split('+')[0]

function Find-Program([string]$Name, [string]$Hint, [string[]]$Folders = @()) {
    $found = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
    foreach ($folder in $Folders) {
        # Where its installer puts it: a session from before that install lacks it on its PATH.
        if (-not $found -and (Test-Path (Join-Path $folder $Name))) { $found = Join-Path $folder $Name }
    }

    if (-not $found) { throw "$Name was not found for $env:USERNAME. $Hint" }
    return $found
}

$git = Find-Program 'git.exe' 'Install Git for Windows.'
$hc = Find-Program 'hc.exe' 'Install herdr-core.' @((Join-Path $env:LOCALAPPDATA 'Programs' 'herdr-core'))

# Agents run their commands and hooks in Git Bash. git.exe is in cmd\, bin\ or mingw64\bin\ of the installation.
$gitRoot = Split-Path (Split-Path $git)
if ((Split-Path $gitRoot -Leaf) -eq 'mingw64') { $gitRoot = Split-Path $gitRoot }
$bash = Join-Path $gitRoot 'bin' 'bash.exe'
if (-not (Test-Path $bash)) {
    throw "Git at '$git' comes without Git Bash ('$bash'), which the agent needs; install Git for Windows."
}

foreach ($folder in @('data', 'workspaces', 'ssh')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $root $folder) | Out-Null
}

$folder = Join-Path $versions $version
robocopy $Source $folder /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "Copying the worker to $folder failed (robocopy exit code $LASTEXITCODE)."
}

$global:LASTEXITCODE = 0
Copy-Item (Join-Path $folder 'start.ps1') $start -Force
Copy-Item (Join-Path $folder 'control.ps1') $control -Force
Remove-Paths @($app)
Get-ChildItem $versions -Directory | Where-Object Name -NE $version | ForEach-Object { Remove-Item $_.FullName -Recurse -Force }

if (-not (Test-Path $sshKey)) {
    ssh-keygen -q -t ed25519 -N '' -C "agentswarm-worker@$($env:COMPUTERNAME.ToLowerInvariant())" -f $sshKey
    if ($LASTEXITCODE -ne 0) {
        throw "ssh-keygen failed with exit code $LASTEXITCODE."
    }
}

$values = if (Test-Path $settings) {
    Get-Content $settings -Raw | ConvertFrom-Json -AsHashtable
}
else {
    [ordered]@{
        Worker = [ordered]@{
            Id = $WorkerId ? $WorkerId : ($env:COMPUTERNAME.ToLowerInvariant() -replace '[^a-z0-9_-]', '-')
            DatabasePath = Join-Path $root 'data' 'worker.db'
            NatsUrl = $NatsUrl
            WorkspaceRoot = Join-Path $root 'workspaces'
            SshKeyPath = $sshKey
            Repositories = @{}
            Workspaces = @()
        }
        Agents = [ordered]@{}
        Hc = [ordered]@{ Command = $hc }
    }
}

# Settings from when Claude Code was the only agent.
if ($values.Contains('Agent')) {
    $claude = $values.Agent
    if ($values.Hc.Claude) { $claude.Command = $values.Hc.Claude }
    if ($claude.Environment.DOCKER_HOST) {
        $values.Hc.Environment = [ordered]@{ DOCKER_HOST = $claude.Environment.DOCKER_HOST }
        $claude.Environment.Remove('DOCKER_HOST')
    }

    $values.Agents = [ordered]@{ claude = $claude }
    $values.Remove('Agent')
    $values.Hc.Remove('Claude')
    $values.Hc.Remove('Runtime')
}

foreach ($repository in $Repositories) {
    if (-not $values.Worker.Repositories.Contains($repository)) { $values.Worker.Repositories[$repository] = @{} }
}

$values.Worker.Workspaces = @(@($values.Worker.Workspaces) + $Workspaces | Where-Object { $_ } | Select-Object -Unique)

$values | ConvertTo-Json -Depth 10 | Set-Content -Path $settings -Encoding utf8NoBOM

# Its key for NATS, by which the master lets it in; one there is stays.
$env:AGENTSWARM_CONFIG = $settings
& (Join-Path $folder $program) nats-key
if ($LASTEXITCODE -ne 0) { throw "The worker could not make its key for NATS (exit code $LASTEXITCODE)." }

Write-Host "Installed the worker '$($values.Worker.Id)' $version; start it with: pwsh -NoProfile -File `"$start`""
Write-Host "Its settings: $settings"
if ($values.Worker.Repositories.Count + $values.Worker.Workspaces.Count -eq 0) {
    Write-Host 'It may work on nothing yet, so it gets no tasks: run again with -Repositories or -Workspaces.'
}

if ($values.Agents.Count -eq 0) {
    Write-Host "It has no agents, so it gets no tasks: 'agentswarm worker apply' brings them, as components."
}

Write-Host 'Its public SSH key, for the forge account it pushes as:'
Get-Content "$sshKey.pub" | Write-Host
