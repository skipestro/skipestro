#Requires -Version 7
# Starts the worker in this terminal. Ctrl+C closes it; a task it was running goes on when it starts again.
#
# When the worker ends to change its version (exit code 75), this starts the one it fetched, on trial: if the master has not
# taken it in after a while, the last version comes back, with the database as it was. src/AgentSwarm.Worker/Updates/Launcher.cs
# has the files both sides use.
param(
    [string]$Program = 'AgentSwarm.Worker.exe',

    # How long a version on trial has; time the machine sleeps does not count.
    [int]$TrialSeconds = 180
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$versions = Join-Path $root 'versions'
$currentFile = Join-Path $root 'current'
$nextFile = Join-Path $root 'next'
$trialFile = Join-Path $root 'trial'
$acceptedFile = Join-Path $root 'accepted'
$failedFile = Join-Path $root 'failed.json'
$backup = Join-Path $root 'backup'
$updateExitCode = 75

$env:AGENTSWARM_LAUNCHER = $root
$env:AGENTSWARM_CONFIG = Join-Path $root 'appsettings.json'
$settings = Get-Content $env:AGENTSWARM_CONFIG -Raw | ConvertFrom-Json
$database = $settings.Worker.DatabasePath

function Read-Line([string]$Path) { (Get-Content $Path -Raw).Trim() }

function Remove-IfThere([string[]]$Paths) {
    foreach ($path in $Paths) { if (Test-Path $path) { Remove-Item $path -Recurse -Force } }
}

# The worker is not running, so its files are at rest; SQLite may have left a log beside the database.
function Copy-Database([string]$From, [string]$To) {
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    $name = Split-Path $database -Leaf
    Remove-IfThere @($name, "$name-wal", "$name-shm" | ForEach-Object { Join-Path $To $_ })
    foreach ($file in $name, "$name-wal", "$name-shm") {
        $path = Join-Path $From $file
        if (Test-Path $path) { Copy-Item $path $To }
    }
}

function Restore-Last {
    if (Test-Path $backup) { Copy-Database $backup (Split-Path $database) }
    Remove-IfThere @($trialFile, $nextFile, $backup)
}

function Complete-Trial {
    $last = Read-Line $currentFile
    $now = Read-Line $trialFile
    Set-Content $currentFile $now
    # This script as the new version has it, for the next start: it is read whole before it runs.
    $script = Join-Path $versions $now 'start.ps1'
    if (Test-Path $script) { Copy-Item $script $PSCommandPath -Force }
    $script = Join-Path $versions $now 'control.ps1'
    if (Test-Path $script) { Copy-Item $script $root -Force }
    # The trial's own file goes last, so that a cut in between is made up for on the next start.
    Remove-IfThere @($nextFile, $failedFile, $backup, $trialFile, $acceptedFile)
    # The last one stays, for a person to go back to by hand.
    Get-ChildItem $versions -Directory | Where-Object Name -NotIn $now, $last | ForEach-Object {
        try { Remove-Item $_.FullName -Recurse -Force } catch { Write-Warning "Could not remove $($_.FullName): $_" }
    }
    Write-Host "Version $now is in use."
}

function Start-Version([string]$Version) {
    $folder = Join-Path $versions $Version
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $folder $Program))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $folder
    [Diagnostics.Process]::Start($info)
}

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
    $dockerVersion = $null
    while (-not $dockerVersion -and -not $wsl.HasExited -and (Get-Date) -lt $deadline) {
        try { $dockerVersion = (Invoke-RestMethod "$($dockerHost -replace '^tcp:', 'http:')/version" -TimeoutSec 3).Version }
        catch { Start-Sleep -Seconds 1 }
    }

    if ($dockerVersion) { Write-Host "Docker $dockerVersion is running." }
    else { Write-Warning 'Docker in WSL does not answer: the worker starts without it.' }
}

$worker = $null
$exitCode = 0
try {
    # A trial cut short, by a power failure or by closing the terminal.
    if (Test-Path $trialFile) {
        if (Test-Path $acceptedFile) { Complete-Trial } else { Restore-Last }
    }

    while ($true) {
        $trial = $false
        if (Test-Path $nextFile) {
            $next = Read-Line $nextFile
            Remove-IfThere @($acceptedFile, $failedFile, $backup)
            Copy-Database (Split-Path $database) $backup
            Set-Content $trialFile $next
            $trial = $true
            Write-Host "Trying version $next..."
        }

        $problem = $null
        try { $worker = Start-Version ($trial ? $next : (Read-Line $currentFile)) }
        catch {
            if (-not $trial) { throw }
            $problem = "It could not be started: $($_.Exception.Message)"
        }

        $waited = 0
        while ($trial -and -not $problem) {
            if (Test-Path $acceptedFile) {
                Complete-Trial
                $trial = $false
            }
            elseif ($worker.HasExited) { $problem = "It ended with exit code $($worker.ExitCode) before the master had taken it in." }
            elseif ($waited -ge $TrialSeconds) {
                $problem = "The master had not taken it in after $TrialSeconds seconds."
                $worker.Kill($true)
                $worker.WaitForExit()
            }
            else {
                Start-Sleep -Milliseconds 500
                $waited += 0.5
            }
        }

        # Taken in at the last moment: it may have done something since, so there is no way back.
        if ($problem -and (Test-Path $acceptedFile)) {
            Complete-Trial
            continue
        }

        if ($problem) {
            Write-Warning "Version $next failed, going back to $(Read-Line $currentFile). $problem"
            Restore-Last
            [ordered]@{ version = $next; at = [DateTimeOffset]::UtcNow.ToString('O'); error = $problem } | ConvertTo-Json | Set-Content $failedFile
            continue
        }

        # In steps, so that Ctrl+C is heard here too.
        while (-not $worker.WaitForExit(500)) { }
        $exitCode = $worker.ExitCode
        if ($exitCode -ne $updateExitCode -or -not (Test-Path $nextFile)) { break }
    }
}
finally {
    # Ctrl+C reaches the worker as well, which puts its task aside before it ends.
    if ($worker -and -not $worker.HasExited) { $worker.WaitForExit() }
    if ($wsl -and -not $wsl.HasExited) { $wsl.StandardInput.Close() }
}

exit $exitCode
