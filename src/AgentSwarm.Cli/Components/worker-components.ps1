# Runs on a worker's machine, as the worker's user, for `agentswarm worker plan`, `apply` and `export`; and on any machine,
# as an administrator, for `agentswarm components prepare`. It gets everything through its input and lies nowhere there.
# Its last line is the answer as JSON, behind a mark; what comes before is for the person.
#
# A component lies in a folder beside the worker's database, where the worker checks it (ComponentChecker), with
#   parameters.json   its parameters but for the secrets, for its scripts to read
#   installed.json    what was done: the package's hash, whether the component was there before, the settings it brought
# Its install.ps1 may write settings.json with settings for the worker, where null takes one out, and says with exit code
# 10 that its install-admin.ps1 has to run first.
param($Request)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$needsPreparing = 10
$root = Join-Path $env:LOCALAPPDATA 'AgentSwarm' 'Worker'
$settingsPath = Join-Path $root 'appsettings.json'

function Write-Line([string]$Text) { [Console]::Out.WriteLine($Text) }

function Write-Answer($Answer) { Write-Line "##agentswarm $($Answer | ConvertTo-Json -Depth 20 -Compress -EscapeHandling EscapeNonAscii)" }

function Read-Json([string]$Path) { if (Test-Path -LiteralPath $Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable } }

# Whole or not at all.
function Write-Json([string]$Path, $Value) {
    ConvertTo-Json $Value -Depth 20 | Set-Content -LiteralPath "$Path.new" -Encoding utf8NoBOM
    Move-Item -LiteralPath "$Path.new" $Path -Force
}

# The worker reads its settings without regard to case.
function Find-Key($Table, [string]$Name) { @($Table.Keys) | Where-Object { $_ -eq $Name } | Select-Object -First 1 }

function Test-Table($Value) { $Value -is [Collections.IDictionary] }

function Get-Setting([string]$Path) {
    $value = $settings
    foreach ($part in $Path -split ':') {
        $key = if (Test-Table $value) { Find-Key $value $part }
        if ($null -eq $key) { return $null }
        $value = $value[$key]
    }

    return , $value
}

function Set-Setting([string]$Path, $Value) {
    $parts = $Path -split ':'
    $table = $settings
    foreach ($part in $parts | Select-Object -SkipLast 1) {
        $key = (Find-Key $table $part) ?? $part
        if (-not (Test-Table $table[$key])) { $table[$key] = [ordered]@{} }
        $table = $table[$key]
    }

    $table[((Find-Key $table $parts[-1]) ?? $parts[-1])] = $Value
}

# An empty text is what somebody left out.
function Test-Setting([string]$Path) {
    $value = Get-Setting $Path
    return $null -ne $value -and '' -ne "$value"
}

# Takes the tables with it that are empty then.
function Remove-Setting([string]$Path) {
    $parts = $Path -split ':'
    for ($length = $parts.Count; $length -gt 0; $length--) {
        $table = $length -eq 1 ? $settings : (Get-Setting ($parts[0..($length - 2)] -join ':'))
        $key = if (Test-Table $table) { Find-Key $table $parts[$length - 1] }
        if ($null -eq $key) { continue }
        if ($length -lt $parts.Count -and (-not (Test-Table $table[$key]) -or $table[$key].Count -gt 0)) { return }
        $table.Remove($key)
    }
}

function Get-Leaves($Table, [string]$Prefix = '') {
    foreach ($key in @($Table.Keys)) {
        if (Test-Table $Table[$key]) { Get-Leaves $Table[$key] "$Prefix${key}:" }
        else { [pscustomobject]@{ Path = "$Prefix$key"; Value = $Table[$key] } }
    }
}

# The SSH server gives its sessions the PATH from when it started.
function Update-Path {
    $folders = @($env:PATH; 'Machine', 'User' | ForEach-Object { [Environment]::GetEnvironmentVariable('PATH', $_) }) -join [IO.Path]::PathSeparator
    $env:PATH = ($folders -split [IO.Path]::PathSeparator | Where-Object { $_ } | Select-Object -Unique) -join [IO.Path]::PathSeparator
}

function Expand-Package([string]$Content, [string]$Folder) {
    if (Test-Path -LiteralPath $Folder) { Remove-Item -LiteralPath $Folder -Recurse -Force }
    New-Item -ItemType Directory -Path $Folder | Out-Null
    $zip = Join-Path $Folder 'package.zip'
    [IO.File]::WriteAllBytes($zip, [Convert]::FromBase64String($Content))
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $Folder)
    Remove-Item -LiteralPath $zip
}

# Returns the exit code, 0 for a script that is not there; what it says goes to the person.
function Invoke-Script([string]$Folder, [string]$Name) {
    $script = Join-Path $Folder $Name
    if (-not (Test-Path -LiteralPath $script)) { return 0 }
    Update-Path
    Push-Location -LiteralPath $Folder
    try { pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script 2>&1 | ForEach-Object { Write-Line "    $_" } }
    finally { Pop-Location }
    return $LASTEXITCODE
}

# Whether a component is there already, by its own check; false without one.
function Test-Ready([string]$Folder) {
    $script = Join-Path $Folder 'check.ps1'
    if (-not (Test-Path -LiteralPath $script)) { return $false }
    Update-Path
    Push-Location -LiteralPath $Folder
    try {
        $answer = pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script 2>$null | Out-String
        return $LASTEXITCODE -eq 0 -and -not ($answer | ConvertFrom-Json -AsHashtable).problem
    }
    catch { return $false }
    finally { Pop-Location }
}

function Get-Running {
    Get-Process AgentSwarm.Worker -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Path } |
        Where-Object { $_.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
}

function Remove-Component([string]$Name, [bool]$Purge) {
    $folder = Join-Path $components $Name
    $record = Read-Json (Join-Path $folder 'installed.json')
    if (-not $record) { return }
    if ($record.adopted) { Write-Line "Removing ${Name}: it was there before, so only its settings go." }
    else {
        Write-Line "Removing $Name..."
        $env:AGENTSWARM_PURGE = $Purge ? '1' : $null
        $code = Invoke-Script $folder 'uninstall.ps1'
        if ($code -ne 0) { throw "its uninstall.ps1 failed with exit code $code" }
    }

    # What says that the component is there goes too, with settings of a person's own in it: an agent the worker still
    # had settings for would still be given tasks.
    $detect = (Read-Json (Join-Path $folder 'component.json')).detect
    foreach ($path in @($record.settings) + @($detect) | Where-Object { $_ }) { Remove-Setting $path }
    Write-Json $settingsPath $settings
    Remove-Item -LiteralPath $folder -Recurse -Force
}

function Install-Component($Component) {
    $name = $Component.name
    $folder = Join-Path $components $name
    $recordPath = Join-Path $folder 'installed.json'
    $record = Read-Json $recordPath
    $before = @($record.settings | Where-Object { $_ })
    Write-Line "Installing $name..."

    # Put together elsewhere, so that the component is never there without the record of what it brought.
    $staging = Join-Path $root 'component.new'
    Expand-Package $Component.package $staging
    Write-Json (Join-Path $staging 'parameters.json') $Component.parameters
    $runs = Test-Path -LiteralPath (Join-Path $staging 'run.ps1')
    if ($runs -and -not (Select-String -LiteralPath (Join-Path $root 'start.ps1') -Pattern 'run.ps1' -SimpleMatch -Quiet)) {
        throw 'the worker is of a version that cannot run it; have it updated first'
    }

    # One that did not get to its end is not taken for one that was there before.
    $adopted = [bool]($record ? $record.adopted : $Component.found)
    foreach ($path in @($Component.settings.Keys)) { Set-Setting $path $Component.settings[$path] }
    $brought = @($Component.settings.Keys) + @($Component.secrets | Where-Object { $_ -and (Test-Setting $_) })
    $record = [ordered]@{ hash = $Component.hash; adopted = $adopted; pending = $true; settings = @($before + $brought | Select-Object -Unique) }
    Write-Json (Join-Path $staging 'installed.json') $record
    New-Item -ItemType Directory -Force -Path $components | Out-Null
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    Move-Item -LiteralPath $staging $folder
    Write-Json $settingsPath $settings

    $code = Invoke-Script $folder 'install.ps1'
    if ($code -eq $needsPreparing) {
        $state.administrator = $true
        throw 'an administrator has to prepare the machine for it first'
    }

    if ($code -ne 0) { throw "its install.ps1 failed with exit code $code" }
    $own = Read-Json (Join-Path $folder 'settings.json')
    if ($own) {
        foreach ($leaf in Get-Leaves $own) {
            if ($null -eq $leaf.Value) { Remove-Setting $leaf.Path }
            else {
                Set-Setting $leaf.Path $leaf.Value
                $brought += $leaf.Path
            }
        }
    }

    foreach ($path in $before | Where-Object { $brought -notcontains $_ }) { Remove-Setting $path }
    Write-Json $settingsPath $settings
    $record.settings = @($brought | Select-Object -Unique)
    $record.pending = $false
    Write-Json $recordPath $record
}

$current = $null
$state = @{ administrator = $false }
$prepared = $null
try {
    if ($Request.action -eq 'prepare') {
        if (-not [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw "$env:USERNAME is no administrator of $env:COMPUTERNAME"
        }

        # In the administrator's profile: TEMP may be a folder of the whole machine, where any user could change the script.
        $prepared = Join-Path $HOME "agentswarm-$([Guid]::NewGuid().ToString('N'))"
        Expand-Package $Request.package $prepared
        Write-Json (Join-Path $prepared 'parameters.json') $Request.parameters
        $code = Invoke-Script $prepared 'install-admin.ps1'
        if ($code -ne 0) { throw "install-admin.ps1 failed with exit code $code" }
        Write-Answer @{ done = $true }
        return
    }

    $settings = Read-Json $settingsPath
    if (-not $settings) { throw "no worker is installed for $env:USERNAME on $env:COMPUTERNAME" }
    $components = $settings.Worker.ComponentsPath ?? (Join-Path (Split-Path $settings.Worker.DatabasePath) 'components')
    if ($Request.action -eq 'inspect') {
        $values = @{}
        foreach ($path in $Request.values) {
            $value = Get-Setting $path
            if ($null -ne $value -and -not (Test-Table $value)) { $values[$path] = [string]$value }
        }

        $installed = @(Get-ChildItem $components -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            $record = Read-Json (Join-Path $_.FullName 'installed.json')
            if ($record) {
                @{
                    name = $_.Name; hash = $record.hash; adopted = [bool]$record.adopted; pending = [bool]$record.pending
                    parameters = (Read-Json (Join-Path $_.FullName 'parameters.json')) ?? @{}
                }
            }
        })
        Write-Answer @{
            workerId = $settings.Worker.Id
            running = [bool](Get-Running)
            repositories = @($settings.Worker.Repositories.Keys)
            workspaces = @($settings.Worker.Workspaces | Where-Object { $_ })
            components = $installed
            values = $values
            present = @($Request.present | Where-Object { $_ -and (Test-Setting $_) })
        }
        return
    }

    # Asked while the worker still runs: what a component needs, such as a WSL distribution, may go down with it.
    if ($Request.action -eq 'find') {
        $trial = Join-Path $root 'component.check'
        try {
            $found = @(foreach ($component in $Request.components) {
                Expand-Package $component.package $trial
                Write-Json (Join-Path $trial 'parameters.json') $component.parameters
                if (Test-Ready $trial) { $component.name }
            })
        }
        finally { if (Test-Path -LiteralPath $trial) { Remove-Item -LiteralPath $trial -Recurse -Force } }
        Write-Answer @{ found = $found }
        return
    }

    # Not while the master starts or updates the worker (control.ps1).
    try { $turn = [IO.File]::Open((Join-Path $root 'control.lock'), 'OpenOrCreate', 'Write', 'None') }
    catch [IO.IOException] { throw 'the master is at work on the worker; try again in a moment' }
    if (Get-Running) { throw 'the worker is running' }
    foreach ($current in $Request.remove) { Remove-Component $current ([bool]$Request.purge) }
    foreach ($component in $Request.install) {
        $current = $component.name
        Install-Component $component
    }

    $current = $null
    if (-not (Test-Table $settings.Worker.Repositories)) { $settings.Worker.Repositories = [ordered]@{} }
    foreach ($repository in $Request.repositories) {
        if ($null -eq (Find-Key $settings.Worker.Repositories $repository)) { $settings.Worker.Repositories[$repository] = @{} }
    }

    foreach ($repository in @($settings.Worker.Repositories.Keys) | Where-Object { $Request.repositories -notcontains $_ }) {
        $settings.Worker.Repositories.Remove($repository)
    }

    $settings.Worker.Workspaces = @($Request.workspaces)
    Write-Json $settingsPath $settings
    Write-Answer @{ done = $true }
}
catch {
    Write-Answer @{ error = $_.Exception.Message; component = $current; administrator = $state.administrator }
}
finally {
    if ($turn) { $turn.Dispose() }
    if ($prepared -and (Test-Path -LiteralPath $prepared)) { Remove-Item -LiteralPath $prepared -Recurse -Force }
}
