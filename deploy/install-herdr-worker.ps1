#Requires -Version 7
<#
.SYNOPSIS
    Installs, upgrades or removes a worker that runs its sessions in herdr terminals, for one user and without
    administrator rights, on this machine or on another one over SSH.

.DESCRIPTION
    Unlike deploy/install-worker.ps1 it registers no service: the worker belongs to the user whose herdr shows its
    terminals, and is started and closed by hand, best in a herdr terminal of its own (README.md, "A worker in
    herdr"). The user needs Git for Windows, PowerShell 7, herdr-core (hc) and Claude Code as claude.exe.

    With -Target it copies the build and itself to that machine and runs there as the user of the SSH connection,
    which has to work with a key. deploy/connect-worker.ps1 then gives that machine the way to NATS and the forge.

    It asks for the Claude subscription token (made by `claude setup-token`) while the settings hold none. To enter
    another one, remove the worker with -Uninstall, which takes the settings along, and install it again.

    What goes where, under %LOCALAPPDATA%\AgentSwarm\Worker of that user:
      app\               the worker, replaced on every upgrade
      start.ps1          starts it; Ctrl+C closes it
      appsettings.json   its settings: the repositories it serves, the Claude subscription token or API key
      ssh\               its SSH key, whose public half goes to the forge account it pushes as
      data\              its database, and the Claude Code configuration of its sessions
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

    # Repositories of the master's catalog the worker serves, added to those in the settings.
    [string[]]$Repositories = @(),

    # Remove the program and the settings with the token; the SSH key and the data stay for the next install.
    [switch]$Uninstall,

    # With -Uninstall: remove the SSH key and the data too, unfinished working copies among them.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$program = 'AgentSwarm.Worker.exe'

# `pwsh <script> -Repositories a,b` passes the list as one string.
$Repositories = @($Repositories -split ',' | Where-Object { $_ })

if (-not $Uninstall -and -not (Test-Path (Join-Path $Source $program))) {
    throw "No worker build in '$Source'. Run deploy/publish.ps1 first, or point -Source at a build."
}

function Invoke-Remote([string]$Script) {
    # Encoded, so that neither shell on the way takes the quotes apart. Without the two settings, PowerShell
    # writes its messages and progress to stderr as well, as XML.
    $bytes = [Text.Encoding]::Unicode.GetBytes("`$ProgressPreference = 'SilentlyContinue'; `$ErrorActionPreference = 'Stop'; $Script")
    # With a terminal there, the script can ask for the token itself, and it stays off every command line.
    $terminal = [Console]::IsInputRedirected ? '-T' : '-t'
    ssh $terminal -o BatchMode=yes $Target "pwsh -NoProfile -OutputFormat Text -EncodedCommand $([Convert]::ToBase64String($bytes))"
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
$app = Join-Path $root 'app'
$start = Join-Path $root 'start.ps1'
$settings = Join-Path $root 'appsettings.json'
$sshKey = Join-Path $root 'ssh' 'id_ed25519'

$running = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($program)) -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq (Join-Path $app $program) }
if ($running) {
    throw 'The worker is running: close it first with Ctrl+C in its terminal.'
}

if ($Uninstall) {
    foreach ($path in ($RemoveData ? @($root) : @($app, $start, $settings))) {
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }

    Write-Host ($RemoveData ? 'The worker is removed, with its settings, SSH key and data.' : "The worker is removed with its settings; its SSH key and data stay in $root.")
    return
}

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
$claude = Find-Program 'claude.exe' 'Install Claude Code with its own installer, not with npm: irm https://claude.ai/install.ps1 | iex' @((Join-Path $HOME '.local' 'bin'))

# Claude Code runs its commands and hooks in Git Bash. git.exe is in cmd\, bin\ or mingw64\bin\ of the installation.
$gitRoot = Split-Path (Split-Path $git)
if ((Split-Path $gitRoot -Leaf) -eq 'mingw64') { $gitRoot = Split-Path $gitRoot }
$bash = Join-Path $gitRoot 'bin' 'bash.exe'
if (-not (Test-Path $bash)) {
    throw "Git at '$git' comes without Git Bash ('$bash'), which the agent needs; install Git for Windows."
}

foreach ($folder in @('data', 'workspaces', 'ssh')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $root $folder) | Out-Null
}

robocopy $Source $app /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "Copying the worker to $app failed (robocopy exit code $LASTEXITCODE)."
}

$global:LASTEXITCODE = 0

@'
# Starts the worker in this terminal. Ctrl+C closes it; a task it was running goes on when it starts again.
$env:AGENTSWARM_CONFIG = Join-Path $PSScriptRoot 'appsettings.json'
Set-Location (Join-Path $PSScriptRoot 'app')
& (Join-Path $PSScriptRoot 'app' 'AgentSwarm.Worker.exe')
exit $LASTEXITCODE
'@ | Set-Content -Path $start -Encoding utf8NoBOM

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
        }
        Agent = [ordered]@{
            Runtime = 'Hc'
            Environment = [ordered]@{
                CLAUDE_CODE_OAUTH_TOKEN = ''
                CLAUDE_CODE_GIT_BASH_PATH = $bash
            }
        }
        Hc = [ordered]@{
            Command = $hc
            Claude = $claude
        }
    }
}

foreach ($repository in $Repositories) {
    if (-not $values.Worker.Repositories.Contains($repository)) { $values.Worker.Repositories[$repository] = @{} }
}

$environment = $values.Agent.Environment
if (-not $environment.CLAUDE_CODE_OAUTH_TOKEN -and -not $environment.ANTHROPIC_API_KEY -and -not [Console]::IsInputRedirected) {
    $environment.CLAUDE_CODE_OAUTH_TOKEN = (Read-Host -MaskInput 'Claude token, from `claude setup-token` (Enter to skip)').Trim()
}

$values | ConvertTo-Json -Depth 10 | Set-Content -Path $settings -Encoding utf8NoBOM

$version = (Get-Item (Join-Path $app $program)).VersionInfo.ProductVersion
Write-Host "Installed the worker '$($values.Worker.Id)' $version; start it with: pwsh -NoProfile -File `"$start`""
Write-Host "Its settings: $settings"
if ($values.Worker.Repositories.Count -eq 0) {
    Write-Host 'It serves no repositories yet, so it gets no tasks: run again with -Repositories.'
}

if (-not $environment.CLAUDE_CODE_OAUTH_TOKEN -and -not $environment.ANTHROPIC_API_KEY) {
    Write-Host 'The agent cannot sign in to Claude yet, so the master gives the worker no tasks: run again in a'
    Write-Host 'terminal to enter a token, or put it into CLAUDE_CODE_OAUTH_TOKEN there.'
}

Write-Host 'Its public SSH key, for the forge account it pushes as:'
Get-Content "$sshKey.pub" | Write-Host
