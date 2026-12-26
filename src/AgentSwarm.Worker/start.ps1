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

# Docker from before it was a component, until the worker is given that, which takes this setting out.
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

# A component may have a run.ps1, for what has to run as long as the worker does. It writes a line once that is up, and
# ends when its input is closed, which happens however this terminal ends.
$components = $settings.Worker.ComponentsPath
if (-not $components -and $settings.Worker.DatabasePath) { $components = Join-Path (Split-Path $settings.Worker.DatabasePath) 'components' }
$scripts = @(if ($components) { Get-ChildItem (Join-Path $components '*' 'run.ps1') -ErrorAction SilentlyContinue })
$held = [Collections.Generic.List[object]]::new()

$worker = $null
try {
    foreach ($script in $scripts) {
        $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        foreach ($argument in '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $script.FullName) { $info.ArgumentList.Add($argument) }
        $info.WorkingDirectory = $script.DirectoryName
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        $info.CreateNoWindow = $true
        $process = [Diagnostics.Process]::Start($info)
        $held.Add([pscustomobject]@{
            Name = $script.Directory.Name
            Process = $process
            Ready = $process.StandardOutput.ReadLineAsync()
            Error = $process.StandardError.ReadToEndAsync()
        })
    }

    $deadline = (Get-Date).AddSeconds(60)
    foreach ($one in $held) {
        Write-Host "Waiting for $($one.Name)..."
        while (-not $one.Ready.Wait(200) -and (Get-Date) -lt $deadline) { }
        if (-not $one.Ready.IsCompleted) { Write-Warning "$($one.Name) is not up yet: the worker starts without it." }
        elseif ($null -eq $one.Ready.Result) { Write-Warning "$($one.Name) did not come up: $($one.Error.Result.Trim())" }
        else {
            Write-Host $one.Ready.Result
            # Read on, or it would wait for its reader.
            $one.Process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null) | Out-Null
        }
    }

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
    foreach ($one in $held) { $one.Process.StandardInput.Close() }
    $deadline = (Get-Date).AddSeconds(10)
    foreach ($one in $held) {
        $left = [int][Math]::Max(0, ($deadline - (Get-Date)).TotalMilliseconds)
        if (-not $one.Process.WaitForExit($left)) { $one.Process.Kill($true) }
    }
}

exit $worker.ExitCode
