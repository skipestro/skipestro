#Requires -Version 7
<#
.SYNOPSIS
    Installs, upgrades or removes a worker that runs its sessions in herdr terminals, for one user and without
    administrator rights, on this machine or on another one over SSH.

.DESCRIPTION
    The worker is no service: it belongs to the user whose herdr shows its terminals, and is started and closed by
    hand, best in a herdr terminal of its own (README.md, "Installing a worker on Windows"). The user needs Git for Windows, PowerShell 7,
    herdr-core (hc) and the agents the worker is to run: Claude Code as claude.exe, Qwen Code installed with npm.

    With -Target it copies the build and itself to that machine and runs there as the user of the SSH connection,
    which has to work with a key. `agentswarm worker add` runs it so, after it has the master open a tunnel, through
    which that machine reaches NATS and the forge.

    -Agents adds agents to the worker's settings and -RemoveAgents takes them out, with all of their settings; the
    first install adds claude if none is named. For claude it asks for the subscription token (made by
    `claude setup-token`) while the settings hold none; for qwen for the address of the model's server and the
    model's name. To enter others, remove the agent and add it again.

    -Docker gives the worker's sessions and hooks a Docker of the user's own: Docker Engine in the WSL distribution
    Ubuntu, both installed if missing. start.ps1 keeps the distribution running while the worker runs. It needs
    WSL, which deploy/install-prerequisites.ps1 installs, and switches the user's WSL to mirrored networking, which
    Windows has since 11 22H2; the first time that restarts the user's distributions. The daemon listens on 127.0.0.1:2375 and asks for no
    password, so any program on the machine can use it.

    What goes where, under %LOCALAPPDATA%\AgentSwarm\Worker of that user:
      app\               the worker, replaced on every upgrade
      start.ps1          starts it; Ctrl+C closes it
      appsettings.json   its settings: the repositories it serves, its agents with their credentials
      ssh\               its SSH key, whose public half goes to the forge account it pushes as
      data\              its database, and the agents' configuration for its sessions
      workspaces\        cached clones and the tasks' working copies

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Repositories test-repo

.EXAMPLE
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Repositories agent-swarm -Docker

.EXAMPLE
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Agents qwen

.EXAMPLE
    pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -RemoveAgents claude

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

    # Agents to add to those in the settings: claude, qwen.
    [string[]]$Agents = @(),

    # Agents to take out of the settings, their credentials with them.
    [string[]]$RemoveAgents = @(),

    # Set up Docker in WSL for the worker; later installs keep it without this.
    [switch]$Docker,

    # Remove the program and the settings with the token; the SSH key, the data and Docker stay for the next install.
    [switch]$Uninstall,

    # With -Uninstall: remove the SSH key and the data too, unfinished working copies among them.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$program = 'AgentSwarm.Worker.exe'

# `pwsh <script> -Repositories a,b` passes the list as one string.
$Repositories = @($Repositories -split ',' | Where-Object { $_ })
$Agents = @($Agents -split ',' | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
$RemoveAgents = @($RemoveAgents -split ',' | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
$knownAgents = @('claude', 'qwen')
foreach ($agent in $Agents) {
    if ($agent -notin $knownAgents) { throw "The worker does not know the agent '$agent'; it knows $($knownAgents -join ', ')." }
}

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
            if ($Docker) { $arguments += ' -Docker' }
            if ($WorkerId) { $arguments += " -WorkerId $(& $quote $WorkerId)" }
            foreach ($list in @{ Repositories = $Repositories; Agents = $Agents; RemoveAgents = $RemoveAgents }.GetEnumerator()) {
                if ($list.Value) { $arguments += " -$($list.Key) $(($list.Value | ForEach-Object { & $quote $_ }) -join ',')" }
            }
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

# Agents run their commands and hooks in Git Bash. git.exe is in cmd\, bin\ or mingw64\bin\ of the installation.
$gitRoot = Split-Path (Split-Path $git)
if ((Split-Path $gitRoot -Leaf) -eq 'mingw64') { $gitRoot = Split-Path $gitRoot }
$bash = Join-Path $gitRoot 'bin' 'bash.exe'
if (-not (Test-Path $bash)) {
    throw "Git at '$git' comes without Git Bash ('$bash'), which the agent needs; install Git for Windows."
}

# Lets WSL share the network of Windows. Its forwarding of ports otherwise drops a connection as soon as the client closes
# its side, and `docker run` and `docker exec` do so at once: their output would be lost.
function Set-MirroredNetworking([string]$Wsl, [string]$Path = (Join-Path $HOME '.wslconfig')) {
    if ([Environment]::OSVersion.Version.Build -lt 22621) {
        Write-Warning 'This Windows has no mirrored networking for WSL: docker run and docker exec will show no output from Windows.'
        return
    }

    $lines = @(if (Test-Path $Path) { Get-Content $Path })
    $current = $lines | Where-Object { $_ -match '^\s*networkingMode\s*=' } | Select-Object -Last 1
    if ($current) {
        if ($current -notmatch '=\s*"?mirrored\b') {
            Write-Warning "$Path sets '$($current.Trim())', which is kept: without 'mirrored', docker run and docker exec may show no output from Windows."
        }

        return
    }

    $section = -1
    for ($i = 0; $i -lt $lines.Count -and $section -lt 0; $i++) {
        if ($lines[$i] -match '^\s*\[wsl2\]') { $section = $i }
    }

    $setting = 'networkingMode=mirrored'
    $lines = if ($section -lt 0) { @($lines) + '[wsl2]' + $setting }
    else { @($lines[0..$section]) + $setting + @($lines | Select-Object -Skip ($section + 1)) }

    Set-Content -Path $Path -Value $lines -Encoding utf8NoBOM
    Write-Host "Switched WSL to mirrored networking in $Path; restarting WSL..."
    & $Wsl --shutdown
}

# Docker Engine in WSL for this user, reachable from Windows. Everything there runs as root, which needs no password.
function Install-Docker([string]$Distribution) {
    $wsl = Join-Path $env:ProgramFiles 'WSL' 'wsl.exe'
    if (-not (Test-Path $wsl)) { throw 'WSL is not installed: run deploy/install-prerequisites.ps1 as administrator.' }

    # Its messages are UTF-16 otherwise.
    $env:WSL_UTF8 = '1'
    Set-MirroredNetworking $wsl
    if (@(& $wsl --list --quiet) -notcontains $Distribution) {
        Write-Host "Installing $Distribution in WSL..."
        & $wsl --install --distribution $Distribution --no-launch --web-download | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "$Distribution could not be installed (exit code $LASTEXITCODE). Run 'wsl --install -d $Distribution' as $env:USERNAME in a desktop session, then this again."
        }
    }

    Write-Host "Setting up Docker in $Distribution..."
    # The port is a second socket of the packaged unit, so that updates of Docker keep it.
    $script = @'
set -e
if [ ! -d /run/systemd/system ]; then echo 'systemd is off: set systemd=true under [boot] in /etc/wsl.conf' >&2; exit 1; fi
if ! command -v dockerd >/dev/null; then
    curl -fsSL https://get.docker.com -o /tmp/get-docker.sh
    sh /tmp/get-docker.sh
    rm /tmp/get-docker.sh
fi
port=/etc/systemd/system/docker.socket.d/agentswarm.conf
if [ ! -f $port ]; then
    mkdir -p $(dirname $port)
    printf '[Socket]\nListenStream=127.0.0.1:2375\n' > $port
    systemctl daemon-reload
    systemctl stop docker.service docker.socket
fi
systemctl enable --quiet docker.socket docker.service
systemctl start docker.socket docker.service
'@ -replace "`r"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($script))
    & $wsl --distribution $Distribution --user root --exec sh -c "echo $encoded | base64 -d | sh" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Docker could not be set up in $Distribution (exit code $LASTEXITCODE)." }
}

$distribution = 'Ubuntu'
if ($Docker) { Install-Docker $distribution }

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
$settings = Get-Content $env:AGENTSWARM_CONFIG -Raw | ConvertFrom-Json

# The sessions get this from the settings, the repositories' hooks from the worker.
$dockerHost = $settings.Hc.Environment.DOCKER_HOST
if ($dockerHost) { $env:DOCKER_HOST = $dockerHost }

# WSL stops a distribution, and Docker with it, once nothing started from Windows runs in it. This cat does until its
# input is closed, which happens however this terminal ends.
$wsl = $null
if ($settings.Docker.WslDistribution) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:ProgramFiles 'WSL' 'wsl.exe'))
    foreach ($argument in '--distribution', $settings.Docker.WslDistribution, '--exec', 'cat') { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardInput = $true
    # A console of its own, out of reach of the Ctrl+C that closes the worker.
    $info.CreateNoWindow = $true
    $wsl = [Diagnostics.Process]::Start($info)

    Write-Host 'Waiting for Docker in WSL...'
    $deadline = (Get-Date).AddSeconds(60)
    $version = $null
    while (-not $version -and -not $wsl.HasExited -and (Get-Date) -lt $deadline) {
        try { $version = (Invoke-RestMethod "$($dockerHost -replace '^tcp:', 'http:')/version" -TimeoutSec 3).Version }
        catch { Start-Sleep -Seconds 1 }
    }

    if ($version) { Write-Host "Docker $version is running." }
    else { Write-Warning 'Docker in WSL does not answer: the worker starts without it.' }
}

try {
    Set-Location (Join-Path $PSScriptRoot 'app')
    & (Join-Path $PSScriptRoot 'app' 'AgentSwarm.Worker.exe')
}
finally {
    if ($wsl -and -not $wsl.HasExited) { $wsl.StandardInput.Close() }
}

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
        Agents = [ordered]@{}
        Hc = [ordered]@{ Command = $hc }
    }

    if (-not $Agents) { $Agents = @('claude') }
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

foreach ($agent in $RemoveAgents) { $values.Agents.Remove($agent) }
foreach ($agent in $Agents) {
    if (-not $values.Agents.Contains($agent)) { $values.Agents[$agent] = [ordered]@{ Environment = [ordered]@{} } }
}

foreach ($repository in $Repositories) {
    if (-not $values.Worker.Repositories.Contains($repository)) { $values.Worker.Repositories[$repository] = @{} }
}

if ($Docker) {
    if (-not $values.Hc.Environment) { $values.Hc.Environment = [ordered]@{} }
    $values.Hc.Environment.DOCKER_HOST = 'tcp://127.0.0.1:2375'
    # Read by start.ps1 alone.
    $values.Docker = @{ WslDistribution = $distribution }
}

$claude = $values.Agents.claude
if ($claude) {
    $claude.Command = Find-Program 'claude.exe' 'Install Claude Code with its own installer, not with npm: irm https://claude.ai/install.ps1 | iex' @((Join-Path $HOME '.local' 'bin'))
    if (-not $claude.Environment) { $claude.Environment = [ordered]@{} }
    $claude.Environment.CLAUDE_CODE_GIT_BASH_PATH = $bash
    if (-not $claude.Environment.CLAUDE_CODE_OAUTH_TOKEN -and -not $claude.Environment.ANTHROPIC_API_KEY -and -not [Console]::IsInputRedirected) {
        $claude.Environment.CLAUDE_CODE_OAUTH_TOKEN = (Read-Host -MaskInput 'Claude token, from `claude setup-token` (Enter to skip)').Trim()
    }
}

$qwen = $values.Agents.qwen
if ($qwen) {
    # npm installs a batch file, which would take a prompt apart, so the worker runs the script behind it with node.
    Find-Program 'node.exe' 'Install Node.js 22 or later.' | Out-Null
    $hint = 'Install Qwen Code with npm: npm install -g @qwen-code/qwen-code'
    $package = Join-Path (Split-Path (Find-Program 'qwen.cmd' $hint @((Join-Path $env:APPDATA 'npm')))) 'node_modules' '@qwen-code' 'qwen-code'
    if (-not (Test-Path (Join-Path $package 'package.json'))) { throw "Qwen Code is not in '$package'. $hint" }
    $about = Get-Content (Join-Path $package 'package.json') -Raw | ConvertFrom-Json
    if ([version]($about.version -replace '-.*') -lt [version]'0.31.0') {
        throw "Qwen Code $($about.version) lacks settings the worker needs. Update it to 0.31 or later: npm install -g @qwen-code/qwen-code"
    }

    $qwen.Command = Join-Path $package $about.bin.qwen
    if (-not $qwen.Environment) { $qwen.Environment = [ordered]@{} }
    if (-not [Console]::IsInputRedirected) {
        if (-not $qwen.Environment.OPENAI_BASE_URL) {
            $qwen.Environment.OPENAI_BASE_URL = (Read-Host 'Address of the OpenAI-compatible server with the model for Qwen Code, such as http://localhost:8080/v1 (Enter to skip)').Trim()
        }

        if (-not $qwen.Model) { $qwen.Model = (Read-Host 'Name of the model there (Enter to skip)').Trim() }
    }
}

$values | ConvertTo-Json -Depth 10 | Set-Content -Path $settings -Encoding utf8NoBOM

$version = (Get-Item (Join-Path $app $program)).VersionInfo.ProductVersion
Write-Host "Installed the worker '$($values.Worker.Id)' $version; start it with: pwsh -NoProfile -File `"$start`""
Write-Host "Its settings: $settings"
if ($values.Worker.Repositories.Count -eq 0) {
    Write-Host 'It serves no repositories yet, so it gets no tasks: run again with -Repositories.'
}

if ($values.Agents.Count -eq 0) {
    Write-Host 'It has no agents, so it gets no tasks: run again with -Agents.'
}

if ($claude -and -not $claude.Environment.CLAUDE_CODE_OAUTH_TOKEN -and -not $claude.Environment.ANTHROPIC_API_KEY) {
    Write-Host 'Claude Code cannot sign in yet, so the master gives it no tasks: run again in a terminal to enter a'
    Write-Host 'token, or put it into CLAUDE_CODE_OAUTH_TOKEN there.'
}

if ($qwen -and (-not $qwen.Environment.OPENAI_BASE_URL -or -not $qwen.Model)) {
    Write-Host 'Qwen Code has no model yet, so the master gives it no tasks: run again in a terminal to enter one, or put its'
    Write-Host 'server into OPENAI_BASE_URL and its name into Model there.'
}

Write-Host 'Its public SSH key, for the forge account it pushes as:'
Get-Content "$sshKey.pub" | Write-Host
