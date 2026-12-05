#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs, upgrades or removes an AgentSwarm worker node on Windows, as a service.

.DESCRIPTION
    Run as administrator, on a machine whose master is installed (deploy/install-master.ps1). The first run
    installs what the worker needs and is missing (Git for Windows, PowerShell 7 and, for this script, uv),
    copies the worker and its sidecar with a Python environment of their own, creates the machine's SSH key,
    writes a settings file to fill in, registers the worker as a service and waits until it has registered
    with the master. Later runs upgrade the programs and keep the data, the key and the settings. -Uninstall
    removes the service and the programs; the data, the key and the settings stay unless -RemoveData is
    given as well.

    What goes where:
      <InstallRoot>\Worker                 the worker, replaced on every upgrade
      <InstallRoot>\Sidecar                the sidecar, its Python and its environment
      <DataRoot>\Worker\appsettings.json   the worker's settings: its repositories, the Claude API key or
                                           subscription token; readable only by the service and administrators
      <DataRoot>\Worker\ssh                the machine's SSH key, as readable as the settings
      <DataRoot>\Worker\data               the worker's database
      <DataRoot>\Worker\workspaces         cached clones, the tasks' working copies, the hooks' logs

    The worker runs as the virtual account NT SERVICE\AgentSwarm-Worker, without administrator rights: the
    agent and the repository hooks run commands as that account.

    The agent signs in to Claude with an API key (-AnthropicApiKey) or with a subscription's long-lived token
    (-ClaudeOAuthToken, made by `claude setup-token` on any machine where claude is signed in). Either one
    replaces whichever the settings held; without both the settings keep what they have. A worker with
    neither registers all the same, and the master gives it no tasks.

.EXAMPLE
    pwsh deploy/publish.ps1
    pwsh deploy/install-worker.ps1 -AnthropicApiKey sk-ant-...

.EXAMPLE
    claude setup-token
    pwsh deploy/install-worker.ps1 -ClaudeOAuthToken sk-ant-oat01-...
#>
[CmdletBinding()]
param(
    # The builds, as deploy/publish.ps1 writes them: worker\ and sidecar\ inside.
    [string]$Source = (Join-Path $PSScriptRoot '..' 'artifacts' 'publish'),

    [string]$InstallRoot = (Join-Path $env:ProgramFiles 'AgentSwarm'),

    [string]$DataRoot = (Join-Path $env:ProgramData 'AgentSwarm'),

    # The worker's id in the swarm, on the first install; letters, digits, '-' and '_'.
    [string]$WorkerId = (($env:COMPUTERNAME.ToLowerInvariant() -replace '[^a-z0-9_-]', '-')),

    # The NATS server of the master, on the first install.
    [string]$NatsUrl = 'nats://127.0.0.1:4222',

    # The master's address; the installer waits until the worker appears in its list of workers there.
    [string]$MasterUrl = 'http://localhost:5080',

    # The Claude API key the agent works with; written into the settings in place of a key or token there.
    [string]$AnthropicApiKey,

    # A Claude subscription token from `claude setup-token`; written into the settings in place of a key or token there.
    [string]$ClaudeOAuthToken,

    [switch]$Uninstall,

    # With -Uninstall: remove the data, the key and the settings too.
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NodeSetup.ps1')

$service = 'AgentSwarm-Worker'
$workerProgram = Join-Path $InstallRoot 'Worker'
$sidecarProgram = Join-Path $InstallRoot 'Sidecar'
$workerData = Join-Path $DataRoot 'Worker'
$settings = Join-Path $workerData 'appsettings.json'
$sshFolder = Join-Path $workerData 'ssh'
$sshKey = Join-Path $sshFolder 'id_ed25519'
$eventSource = 'AgentSwarm.Worker'

if ($AnthropicApiKey -and $ClaudeOAuthToken) {
    throw 'Give either -AnthropicApiKey or -ClaudeOAuthToken: the agent signs in one way.'
}

if ($Uninstall) {
    Remove-NodeService $service
    Remove-Folders @($workerProgram, $sidecarProgram)
    Remove-EventSource $eventSource
    if ((Test-Path $InstallRoot) -and -not (Get-ChildItem $InstallRoot)) {
        Remove-Item $InstallRoot
    }

    if ($RemoveData) {
        Remove-Folders @($workerData)
        Write-Host 'The worker is removed, with its data, key and settings.'
    }
    else {
        Write-Host "The worker is removed; its data, key and settings stay in $workerData."
    }

    return
}

$workerBuild = Join-Path $Source 'worker'
$sidecarBuild = Join-Path $Source 'sidecar'
if (-not (Test-Path (Join-Path $workerBuild 'AgentSwarm.Worker.exe')) -or -not (Test-Path (Join-Path $sidecarBuild 'uv.lock'))) {
    throw "No worker build in '$Source'. Run deploy/publish.ps1 first, or point -Source at a build."
}

if ($WorkerId -notmatch '^[A-Za-z0-9_-]+$') {
    throw "Worker id '$WorkerId' may contain only letters, digits, '-' and '_'; pass -WorkerId."
}

# Prerequisites. The service sees the machine's PATH, not the PATH of whoever runs this script.
$git = Find-MachineProgram 'git.exe'
if ($null -eq $git) {
    Install-WingetPackage 'Git.Git'
    $git = Join-Path $env:ProgramFiles 'Git' 'cmd' 'git.exe'
}

# Claude Code on Windows runs its commands in Git Bash, which Git for Windows keeps in bin\ next to cmd\.
# git.exe is in cmd\, bin\ or mingw64\bin\ of the installation.
$gitRoot = Split-Path (Split-Path $git)
if ((Split-Path $gitRoot -Leaf) -eq 'mingw64') {
    $gitRoot = Split-Path $gitRoot
}

$bash = Join-Path $gitRoot 'bin' 'bash.exe'
if (-not (Test-Path $bash)) {
    throw "Git at '$git' comes without Git Bash ('$bash'), which the agent needs; install Git for Windows."
}

if ($null -eq (Find-MachineProgram 'pwsh.exe')) {
    Install-WingetPackage 'Microsoft.PowerShell'
}

$uv = Find-WingetProgram 'uv.exe'
if ($null -eq $uv) {
    Install-WingetPackage 'astral-sh.uv'
    $uv = Find-WingetProgram 'uv.exe'
    if ($null -eq $uv) {
        throw 'winget installed uv, but uv.exe was not found.'
    }
}

Stop-NodeService $service

# The programs. The sidecar's Python and environment live in its folder, where the service can read them;
# copies rather than links into this administrator's uv cache, which the service cannot read. The sidecar is
# installed into its environment as a built copy, which uv keeps as long as the version it was built with is
# unchanged, new sources or not: it is rebuilt on every run.
Copy-Program $workerBuild $workerProgram
Copy-Program $sidecarBuild $sidecarProgram -Keep @('.venv', 'python')
$env:UV_PYTHON_INSTALL_DIR = Join-Path $sidecarProgram 'python'
$env:UV_PYTHON_PREFERENCE = 'only-managed'
$env:UV_LINK_MODE = 'copy'
& $uv sync --project $sidecarProgram --frozen --no-dev --no-editable --reinstall-package agentswarm-sidecar --quiet
if ($LASTEXITCODE -ne 0) {
    throw "uv could not prepare the sidecar's environment (exit code $LASTEXITCODE)."
}

$sidecar = Join-Path $sidecarProgram '.venv' 'Scripts' 'agentswarm-sidecar.exe'
if (-not (Test-Path $sidecar)) {
    throw "uv prepared the sidecar, but '$sidecar' is missing."
}

foreach ($folder in @('data', 'workspaces', 'ssh')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $workerData $folder) | Out-Null
}

Set-EventSource $eventSource
$dependsOn = @(Get-Service -Name 'AgentSwarm-NATS' -ErrorAction SilentlyContinue | ForEach-Object Name)
Set-NodeService $service 'AgentSwarm Worker' "`"$(Join-Path $workerProgram 'AgentSwarm.Worker.exe')`"" 'Runs AgentSwarm tasks in Claude Agent SDK sessions.' $dependsOn

# The machine's SSH key: one for every repository, its public half added to the forge account the worker acts as.
if (-not (Test-Path $sshKey)) {
    $keygen = Join-Path $env:SystemRoot 'System32' 'OpenSSH' 'ssh-keygen.exe'
    if (-not (Test-Path $keygen)) {
        $keygen = Join-Path $gitRoot 'usr' 'bin' 'ssh-keygen.exe'
    }

    & $keygen -q -t ed25519 -N '' -C "agentswarm-worker@$($env:COMPUTERNAME)" -f $sshKey
    if ($LASTEXITCODE -ne 0) {
        throw "ssh-keygen failed with exit code $LASTEXITCODE."
    }

    Write-Host "Created the machine's SSH key: $sshKey"
}

# ssh-keygen gives the key an access list of its own, for whoever ran it: the files take the folder's instead,
# and belong to the administrators, an owner ssh accepts from the service as well.
Protect-Secret $sshFolder $service
foreach ($file in @($sshKey, "$sshKey.pub")) {
    Invoke-Icacls $file /reset
    Invoke-Icacls $file /setowner '*S-1-5-32-544'
}

# The settings: written once with what this machine has; the Claude credentials replaced whenever some are given.
if (Test-Path $settings) {
    $values = Get-Content $settings -Raw | ConvertFrom-Json -AsHashtable
}
else {
    $values = @{
        Worker = @{
            Id = $WorkerId
            DatabasePath = Join-Path $workerData 'data' 'worker.db'
            NatsUrl = $NatsUrl
            WorkspaceRoot = Join-Path $workerData 'workspaces'
            SshKeyPath = $sshKey
            Repositories = @{}
        }
        Sidecar = @{
            Command = $sidecar
            Environment = @{
                CLAUDE_CODE_GIT_BASH_PATH = $bash
            }
        }
    }
    Write-Host "Writing the settings to fill in: $settings"
}

# A worker runs one task at a time: the slot count older installs wrote is no longer read.
if ($values.ContainsKey('Worker')) { $values.Worker.Remove('Slots') }
if (-not $values.ContainsKey('Sidecar')) { $values.Sidecar = @{} }
if (-not $values.Sidecar.ContainsKey('Environment')) { $values.Sidecar.Environment = @{} }
$environment = $values.Sidecar.Environment
if ($AnthropicApiKey -or $ClaudeOAuthToken) {
    # An API key wins over a token, so one left behind would keep the new one from being used.
    $environment.Remove('ANTHROPIC_API_KEY')
    $environment.Remove('CLAUDE_CODE_OAUTH_TOKEN')
    if ($AnthropicApiKey) { $environment.ANTHROPIC_API_KEY = $AnthropicApiKey }
    if ($ClaudeOAuthToken) { $environment.CLAUDE_CODE_OAUTH_TOKEN = $ClaudeOAuthToken }
}

$values | ConvertTo-Json -Depth 10 | Set-Content -Path $settings -Encoding utf8NoBOM
Protect-Secret $settings $service
$id = $values.Worker.Id

Grant-ServiceAccess (Join-Path $workerData 'data') $service
Grant-ServiceAccess (Join-Path $workerData 'workspaces') $service
Set-NodeSettingsVariable $service $settings

Start-Service $service
Wait-Until { @(Invoke-RestMethod -Uri "$MasterUrl/workers" -TimeoutSec 5) | Where-Object { $_.id -eq $id } } 60 `
    "The worker '$id' did not register with the master at $MasterUrl within a minute; see the Application event log."

Write-Host "The worker '$id' $(Get-ProgramVersion (Join-Path $workerProgram 'AgentSwarm.Worker.exe')) is running and registered with the master (settings: $settings)."
Write-Host "Add its public SSH key to the forge account it pushes as:"
Get-Content "$sshKey.pub" | Write-Host
if (-not $environment.ANTHROPIC_API_KEY -and -not $environment.CLAUDE_CODE_OAUTH_TOKEN) {
    Write-Host 'The agent has no way to sign in to Claude yet, so the master gives the worker no tasks: run again with'
    Write-Host '-AnthropicApiKey or -ClaudeOAuthToken, or set ANTHROPIC_API_KEY or CLAUDE_CODE_OAUTH_TOKEN under Sidecar:Environment'
    Write-Host 'in the settings and restart the service.'
}
