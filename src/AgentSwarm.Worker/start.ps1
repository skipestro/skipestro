#Requires -Version 7
# Runs the worker in this terminal. Ctrl+C closes it; a task it was running goes on when it starts again. The master starts
# it through control.ps1, which also names the version.
param(
    # By default the only one installed.
    [string]$Version,

    [string]$Program = 'AgentSwarm.Worker.exe'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$versions = Join-Path $root 'versions'
$there = @(Get-ChildItem $versions -Directory | Where-Object Name -NotLike '*.partial' | ForEach-Object Name)
if (-not $Version) {
    if ($there.Count -ne 1) { throw "Say which version to start, with -Version: $($there -join ', ')." }
    $Version = $there[0]
}

$env:AGENTSWARM_CONFIG = Join-Path $root 'appsettings.json'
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
    $dockerVersion = $null
    while (-not $dockerVersion -and -not $wsl.HasExited -and (Get-Date) -lt $deadline) {
        try { $dockerVersion = (Invoke-RestMethod "$($dockerHost -replace '^tcp:', 'http:')/version" -TimeoutSec 3).Version }
        catch { Start-Sleep -Seconds 1 }
    }

    if ($dockerVersion) { Write-Host "Docker $dockerVersion is running." }
    else { Write-Warning 'Docker in WSL does not answer: the worker starts without it.' }
}

$worker = $null
try {
    $folder = Join-Path $versions $Version
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $folder $Program))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $folder
    $worker = [Diagnostics.Process]::Start($info)

    # In steps, so that Ctrl+C is heard here too.
    while (-not $worker.WaitForExit(500)) { }
}
finally {
    # Ctrl+C reaches the worker as well, which puts its task aside before it ends.
    if ($worker -and -not $worker.HasExited) { $worker.WaitForExit() }
    if ($wsl -and -not $wsl.HasExited) { $wsl.StandardInput.Close() }
}

exit $worker.ExitCode
