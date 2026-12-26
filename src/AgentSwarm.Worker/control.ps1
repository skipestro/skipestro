#Requires -Version 7
# What the master may do with this worker over SSH: its key runs this script and nothing else, whatever it asks for
# (src/AgentSwarm.Cli/RemoteScripts.cs). Answers with one line of JSON: { "state": ... } or { "error": ... }.
#
#   start   starts the worker in a herdr terminal, unless it runs already: "Started" or "Running"
#   stop    closes it as Ctrl+C does; a task it was running goes on when it starts again: "Stopped"
param([string]$Command = $env:SSH_ORIGINAL_COMMAND)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
$terminal = 'agentswarm-worker'
$stopSeconds = 45

function Write-Answer([hashtable]$Answer) { $Answer | ConvertTo-Json -Compress }

function Invoke-Hc {
    $output = & $hc @args 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "hc $($args[0]) failed: $($output.Trim())" }
    $output
}

function Test-Terminal { [bool]((Invoke-Hc ls --json | ConvertFrom-Json).terminals | Where-Object { $_.name -eq $terminal -and $_.state -eq 'live' }) }

# One started by hand may be in any terminal.
function Test-Process {
    [bool](Get-Process AgentSwarm.Worker -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) })
}

try {
    $hc = (Get-Content (Join-Path $root 'appsettings.json') -Raw | ConvertFrom-Json).Hc.Command
    switch -CaseSensitive ($Command) {
        'start' {
            if ((Test-Terminal) -or (Test-Process)) { Write-Answer @{ state = 'Running' }; break }
            Invoke-Hc run --bg --no-parent --json --name $terminal '--' pwsh -NoProfile -File (Join-Path $root 'start.ps1') | Out-Null
            Write-Answer @{ state = 'Started' }
        }
        'stop' {
            if (Test-Terminal) {
                Invoke-Hc keys $terminal ctrl+c | Out-Null
                $deadline = (Get-Date).AddSeconds($stopSeconds)
                while (Test-Terminal) {
                    if ((Get-Date) -ge $deadline) { throw "The worker has not closed within $stopSeconds seconds." }
                    Start-Sleep -Milliseconds 500
                }
            }
            elseif (Test-Process) { throw "The worker was started by hand: close it with Ctrl+C in its own terminal." }

            Write-Answer @{ state = 'Stopped' }
        }
        default { throw 'This key may only start and stop the worker.' }
    }
}
catch {
    Write-Answer @{ error = $_.Exception.Message }
    exit 1
}
