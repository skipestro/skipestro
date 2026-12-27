# Runs on a worker's machine, as the worker's user, for `agentswarm upgrade --restore-point` and `agentswarm rollback`. It
# gets everything through its input and lies nowhere there. Its last line is the answer as JSON, behind a mark.
#
# What it keeps lies in the worker's folder, in restore-point\<id>: program\ has the version, data\ the database, point.json
# names the version. restore-point\undone-<rollback> has the database that going back replaced, for a person to look into.
param($Request)

$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'AgentSwarm' 'Worker'
$settingsPath = Join-Path $root 'appsettings.json'
$versions = Join-Path $root 'versions'
$points = Join-Path $root 'restore-point'
$isId = '^[0-9a-f]{32}$'

function Write-Answer($Answer) { [Console]::Out.WriteLine("##agentswarm $($Answer | ConvertTo-Json -Compress -EscapeHandling EscapeNonAscii)") }

function Get-Running {
    Get-Process AgentSwarm.Worker -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Path } |
        Where-Object { $_.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
}

function Remove-Folder([string]$Path) { if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force } }

function Get-Size([string]$Path) { [long](Get-ChildItem -LiteralPath $Path -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum }

# The worker is closed, so the files are at rest; SQLite may have left a log beside the database.
function Copy-Database([string]$Target) {
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    foreach ($suffix in '', '-wal', '-shm') {
        if (Test-Path -LiteralPath "$database$suffix") { Copy-Item -LiteralPath "$database$suffix" $Target }
    }
}

function Remove-Database { foreach ($suffix in '', '-wal', '-shm') { if (Test-Path -LiteralPath "$database$suffix") { Remove-Item -LiteralPath "$database$suffix" -Force } } }

# Once for a rollback: one that goes on after it was cut short would find the restored database here.
function Save-Undone {
    if ($Request.rollback -cnotmatch $isId) { throw 'the rollback has no id' }
    $undone = Join-Path $points "undone-$($Request.rollback)"
    if (Test-Path -LiteralPath $undone) { return }
    Get-ChildItem $points -Directory -Filter 'undone-*' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
    Copy-Database "$undone.partial"
    Rename-Item -LiteralPath "$undone.partial" (Split-Path $undone -Leaf)
}

$turn = $null
try {
    if (-not (Test-Path -LiteralPath $settingsPath)) { throw "no worker is installed for $env:USERNAME on $env:COMPUTERNAME" }
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    $database = $settings.Worker.DatabasePath
    if ($Request.id -and $Request.id -cnotmatch $isId) { throw 'the restore point has no id' }
    $point = if ($Request.id) { Join-Path $points $Request.id }

    if ($Request.action -eq 'inspect') {
        $program = if ($Request.version) { Join-Path $versions $Request.version }
        Write-Answer @{
            workerId = $settings.Worker.Id
            running = [bool](Get-Running)
            hasVersion = [bool]($program -and (Test-Path -LiteralPath $program))
            hasPoint = [bool]($point -and (Test-Path -LiteralPath $point))
            free = [IO.DriveInfo]::new([IO.Path]::GetFullPath($root)).AvailableFreeSpace
            needed = $(if ($program) { Get-Size $program } else { 0 }) + $(if (Test-Path -LiteralPath $database) { (Get-Item -LiteralPath $database).Length } else { 0 })
        }
        return
    }

    if ($Request.action -eq 'stop') {
        # The master may be down, so the script it would run is run here.
        $told = pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $root 'control.ps1') stop | Out-String | ConvertFrom-Json
        if ($told.error) { throw $told.error.TrimEnd('.') }
        if ($told.state -ne 'Stopped') { throw 'the worker did not say that it is closed' }
        Write-Answer @{ done = $true }
        return
    }

    # Not while the master starts or updates the worker (control.ps1).
    try { $turn = [IO.File]::Open((Join-Path $root 'control.lock'), 'OpenOrCreate', 'Write', 'None') }
    catch [IO.IOException] { throw 'the master is at work on the worker; try again in a moment' }

    if ($Request.action -eq 'prune') {
        # Without an id nothing stays.
        Get-ChildItem $points -Directory -ErrorAction SilentlyContinue | Where-Object { -not $Request.id -or $_.Name -ne $Request.id } | Remove-Item -Recurse -Force
        if ((Test-Path -LiteralPath $points) -and -not (Get-ChildItem $points)) { Remove-Item -LiteralPath $points }
        Write-Answer @{ done = $true }
        return
    }

    if (Get-Running) { throw 'the worker is running' }
    switch ($Request.action) {
        'save' {
            $program = Join-Path $versions $Request.version
            if (-not $Request.version -or -not (Test-Path -LiteralPath $program)) { throw "version $($Request.version) is not installed" }
            $partial = "$point.partial"
            Remove-Folder $partial
            New-Item -ItemType Directory -Force -Path $partial | Out-Null
            Copy-Item -LiteralPath $program (Join-Path $partial 'program') -Recurse
            Copy-Database (Join-Path $partial 'data')
            @{ version = $Request.version } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $partial 'point.json') -Encoding utf8NoBOM

            # Whole once it has its name.
            Remove-Folder $point
            Rename-Item -LiteralPath $partial (Split-Path $point -Leaf)
        }
        'restore' {
            if (-not (Test-Path -LiteralPath $point)) { throw 'the restore point is not there any more' }
            $version = (Get-Content -LiteralPath (Join-Path $point 'point.json') -Raw | ConvertFrom-Json).version
            Save-Undone
            Remove-Database
            Get-ChildItem (Join-Path $point 'data') -File | Copy-Item -Destination (Split-Path $database)

            $program = Join-Path $versions $version
            if (-not (Test-Path -LiteralPath $program)) {
                $copy = Join-Path $points 'program.new'
                Remove-Folder $copy
                Copy-Item -LiteralPath (Join-Path $point 'program') $copy -Recurse
                Move-Item -LiteralPath $copy $program
            }

            # A newer one must not be started with this database.
            Get-ChildItem $versions -Directory | Where-Object Name -NE $version | Remove-Item -Recurse -Force
            foreach ($script in 'start.ps1', 'control.ps1') {
                $path = Join-Path $program $script
                if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path $root -Force }
            }
        }
        'reset' {
            # A worker the master will know nothing of: a database of the newer version is of no use to what is installed next.
            New-Item -ItemType Directory -Force -Path $points | Out-Null
            Save-Undone
            Remove-Database
        }
        default { throw "'$($Request.action)' is unknown" }
    }

    Write-Answer @{ done = $true }
}
catch {
    Write-Answer @{ error = $_.Exception.Message }
}
finally {
    if ($turn) { $turn.Dispose() }
}
