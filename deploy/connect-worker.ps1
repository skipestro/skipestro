#Requires -Version 7
<#
.SYNOPSIS
    Lets a worker on another machine reach this machine's NATS and forge, for as long as it runs.

.DESCRIPTION
    Run on the master's machine; Ctrl+C ends it. It keeps an SSH connection to the worker's machine that forwards
    ports of that machine's localhost to the same ports here, so the worker uses the addresses the master does and
    nothing listens on the network. After a lost connection it connects again by itself.

    NATS asks nobody who they are: every program on the worker's machine can use it while this runs. Connect only
    machines you trust as much as this one.

.EXAMPLE
    pwsh deploy/connect-worker.ps1 -Target agent@laptop
#>
[CmdletBinding()]
param(
    # The worker's machine, as ssh takes it (user@host); the connection has to work with a key.
    [Parameter(Mandatory)]
    [string]$Target,

    # The ports to forward: NATS and the forge's SSH.
    [string[]]$Ports = @('4222', '2222'),

    [int]$RetrySeconds = 5
)

$ErrorActionPreference = 'Stop'

# `pwsh <script> -Ports 1,2` passes the list as one string.
$Ports = $Ports -split ','

# Without ExitOnForwardFailure a connection whose ports are still held by the one just lost would stay up
# forwarding nothing; the ServerAlive settings notice a machine that went away without a word.
$options = @(
    '-N', '-T',
    '-o', 'BatchMode=yes',
    '-o', 'ConnectTimeout=10',
    '-o', 'ExitOnForwardFailure=yes',
    '-o', 'ServerAliveInterval=15',
    '-o', 'ServerAliveCountMax=3'
)
foreach ($port in $Ports) {
    $options += @('-R', "127.0.0.1:${port}:127.0.0.1:${port}")
}

while ($true) {
    Write-Host "$(Get-Date -Format 'HH:mm:ss') Connecting $Target to ports $($Ports -join ', ') here; Ctrl+C ends it."
    ssh @options $Target
    Write-Host "$(Get-Date -Format 'HH:mm:ss') The connection ended (exit code $LASTEXITCODE); trying again in $RetrySeconds s."
    Start-Sleep -Seconds $RetrySeconds
}
