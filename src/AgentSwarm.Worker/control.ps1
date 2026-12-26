#Requires -Version 7
# What the master may do with this worker over SSH: its key runs this script and nothing else, whatever it asks for
# (src/AgentSwarm.Cli/RemoteScripts.cs). Answers with one line of JSON: { "state": ... } or { "error": ... }, with
# "again": true where trying again later may help, and "unchanged": true where a switch left the worker as it was.
#
#   start [version]             starts the worker in a herdr terminal, unless one runs: "Started" or "Running". A version that
#                               is not there gives way to the only one that is, as after an installation by hand.
#   stop                        closes it as Ctrl+C does; a task it was running goes on when it starts again: "Stopped"
#   prepare version [current]   fetches a version and tries it on a copy of the database, beside the running worker: "Prepared"
#   switch version              closes the worker if it runs another version, keeps a copy of the database and starts this one:
#                               "Started" or "Running". Safe to repeat wherever it was cut short.
param([string]$Command = $env:SSH_ORIGINAL_COMMAND)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
$versions = Join-Path $root 'versions'
$backups = Join-Path $root 'backup'
$program = 'AgentSwarm.Worker'
$terminal = 'agentswarm-worker'
$label = 'agentswarm.version'
$stopSeconds = 45
$isVersion = '\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?'

function Write-Answer([hashtable]$Answer) { $Answer | ConvertTo-Json -Compress }

function Invoke-Hc {
    $output = & $hc @args 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "hc $($args[0]) failed: $($output.Trim())" }
    $output
}

function Test-Terminal { [bool]((Invoke-Hc ls --json | ConvertFrom-Json).terminals | Where-Object { $_.name -eq $terminal -and $_.state -eq 'live' }) }

# The version of the worker that runs, empty if that cannot be told; null if none runs. One started by hand may be in any terminal.
function Get-Running {
    if (Test-Terminal) { return [string](Invoke-Hc get $terminal --json | ConvertFrom-Json).labels.$label }
    # Read once: a process that ends has no path any more.
    $path = Get-Process $program -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Path } |
        Where-Object { $_.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
    if ($path) { return Split-Path (Split-Path $path) -Leaf }
    return $null
}

function Find-Version([string]$Asked) {
    $there = @(Get-ChildItem $versions -Directory -ErrorAction SilentlyContinue | Where-Object Name -Match "^$isVersion$" | ForEach-Object Name)
    if ($Asked -and $there -contains $Asked) { return $Asked }
    if ($there.Count -eq 1) { return $there[0] }
    throw "Version '$Asked' is not installed; there $($there.Count -eq 0 ? 'is none' : "are $($there -join ', ')")."
}

function Start-Worker([string]$Version) {
    # These two go with the version. This script was read whole before it began.
    foreach ($script in 'start.ps1', 'control.ps1') {
        $path = Join-Path $versions $Version $script
        if (Test-Path $path) { Copy-Item $path $root -Force }
    }

    Invoke-Hc run --bg --no-parent --json --name $terminal --label "$label=$Version" '--' pwsh -NoProfile -File (Join-Path $root 'start.ps1') -Version $Version | Out-Null
    Write-Answer @{ state = 'Started' }
}

function Stop-Worker {
    if (Test-Terminal) {
        Invoke-Hc keys $terminal ctrl+c | Out-Null
        $deadline = (Get-Date).AddSeconds($stopSeconds)
        while (Test-Terminal) {
            if ((Get-Date) -ge $deadline) { throw "The worker has not closed within $stopSeconds seconds." }
            Start-Sleep -Milliseconds 500
        }
    }
    elseif ($null -ne (Get-Running)) { throw 'The worker was started by hand: close it with Ctrl+C in its own terminal.' }
}

# The worker is closed, so its files are at rest; SQLite may have left a log beside the database.
function Save-Database([string]$Version) {
    $target = Join-Path $backups $Version
    if (Test-Path $target) { return }
    $partial = "$target.partial"
    if (Test-Path $partial) { Remove-Item $partial -Recurse -Force }
    New-Item -ItemType Directory -Force $partial | Out-Null
    foreach ($suffix in '', '-wal', '-shm') {
        if (Test-Path "$database$suffix") { Copy-Item "$database$suffix" $partial }
    }

    # Whole once it has its name.
    Rename-Item $partial $Version
    Get-ChildItem $backups -Directory | Sort-Object CreationTimeUtc -Descending | Select-Object -Skip 2 | Remove-Item -Recurse -Force
}

# One command at a time: the master may have lost the connection to the one before. Let go of when the script ends.
function Wait-Turn {
    $deadline = (Get-Date).AddSeconds($stopSeconds)
    while ($true) {
        try { return [IO.File]::Open((Join-Path $root 'control.lock'), 'OpenOrCreate', 'Write', 'None') }
        catch [IO.IOException] {
            if ((Get-Date) -ge $deadline) { throw 'Another command is still at it.' }
            Start-Sleep -Milliseconds 500
        }
    }
}

$unchanged = $false
try {
    $env:AGENTSWARM_CONFIG = Join-Path $root 'appsettings.json'
    $settings = Get-Content $env:AGENTSWARM_CONFIG -Raw | ConvertFrom-Json
    $hc = $settings.Hc.Command
    $database = $settings.Worker.DatabasePath
    if ($Command -cnotmatch "^(start( $isVersion)?|stop|prepare $isVersion( $isVersion)?|switch $isVersion)$") {
        throw 'This key may only start, stop and update the worker.'
    }

    $verb, $version, $current = $Command -split ' '
    if ($verb -ne 'prepare') { $turn = Wait-Turn }
    switch ($verb) {
        'start' {
            if ($null -ne (Get-Running)) { Write-Answer @{ state = 'Running' } }
            else { Start-Worker (Find-Version $version) }
        }
        'stop' {
            Stop-Worker
            Write-Answer @{ state = 'Stopped' }
        }
        'prepare' {
            $running = Get-Running
            $own = Join-Path $versions (Find-Version ($running ? $running : $current)) "$program.exe"
            # Answers for itself.
            & $own prepare $version $root
            exit $LASTEXITCODE
        }
        'switch' {
            $running = Get-Running
            $unchanged = $null -ne $running
            if (-not (Test-Path (Join-Path $versions $version))) { throw "Version $version is not installed." }
            if ($running -eq $version) { Write-Answer @{ state = 'Running' }; break }
            if ($null -ne $running) {
                # What a try before left was saved before the worker went on with the database.
                $stale = Join-Path $backups $version
                if (Test-Path $stale) { Remove-Item $stale -Recurse -Force }
                Stop-Worker
                $unchanged = $false
            }

            Save-Database $version
            Start-Worker $version
        }
    }
}
catch {
    Write-Answer @{ error = $_.Exception.Message; unchanged = $unchanged }
    exit 1
}
