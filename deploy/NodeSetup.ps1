# Helpers of the master's installer; dot-sourced, not run on its own.

function Remove-NodeService([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $service) {
        return
    }

    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }

    sc.exe delete $Name | Out-Null
    Write-Host "Removed the service $Name."
}

function Stop-NodeService([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
}

# Registers the service, or points an existing one at the given command; it runs as its own virtual account.
function Set-NodeService([string]$Name, [string]$DisplayName, [string]$Command, [string]$Description, [string[]]$DependsOn = @()) {
    if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) {
        New-Service -Name $Name -DisplayName $DisplayName -BinaryPathName $Command -StartupType Automatic -DependsOn $DependsOn | Out-Null
        Write-Host "Registered the service $Name."
    }
    else {
        $depend = if ($DependsOn.Count -gt 0) { $DependsOn -join '/' } else { '/' }
        sc.exe config $Name binPath= $Command start= auto depend= $depend | Out-Null
    }

    sc.exe config $Name obj= "NT SERVICE\$Name" | Out-Null
    sc.exe description $Name $Description | Out-Null
    # Restart after a crash: in 10 s, then every minute.
    sc.exe failure $Name reset= 86400 actions= restart/10000/restart/60000/restart/60000 | Out-Null
}

# Registers a service that does one thing with the system's rights and ends. Another service may start it and see whether
# it runs, but not change it.
function Set-OnDemandService([string]$Name, [string]$DisplayName, [string]$Command, [string]$Description, [string]$StartedBy) {
    if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) {
        New-Service -Name $Name -DisplayName $DisplayName -BinaryPathName $Command -StartupType Manual | Out-Null
        Write-Host "Registered the service $Name."
    }
    else {
        sc.exe config $Name binPath= $Command start= demand obj= LocalSystem | Out-Null
    }

    sc.exe description $Name $Description | Out-Null
    $sid = [regex]::Match((sc.exe showsid $StartedBy | Out-String), 'S-1-5-80-[\d-]+').Value
    $rights = (sc.exe sdshow $Name | Out-String).Trim()
    if (-not $sid -or $rights -notmatch '^D:') { throw "The rights to start $Name could not be read." }
    if (-not $rights.Contains($sid)) {
        # Query its status, start it.
        sc.exe sdset $Name ($rights -replace '^D:([A-Z]*)', "D:`$1(A;;LCRP;;;$sid)") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "$StartedBy could not be let start $Name (sc.exe exit code $LASTEXITCODE)." }
    }
}

# Names the file the service reads its settings from, in the service's own environment. Any other variable set
# there by hand (DOCKER_HOST, say) is kept, so installing again does not lose it.
function Set-NodeSettingsVariable([string]$Service, [string]$Settings, [hashtable]$Further = @{}) {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$Service"
    $others = @((Get-ItemProperty -Path $key -Name Environment -ErrorAction SilentlyContinue).Environment |
        Where-Object { $_ -and $_.Split('=')[0] -notin (@('AGENTSWARM_CONFIG') + $Further.Keys) })
    $own = @("AGENTSWARM_CONFIG=$Settings") + @($Further.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })
    Set-ItemProperty -Path $key -Name Environment -Type MultiString -Value ($own + $others)
}

# Runs the script with these variables set in this session's environment, and as they were again afterwards.
function Invoke-WithEnvironment([hashtable]$Variables, [scriptblock]$Script) {
    $before = @{}
    foreach ($name in $Variables.Keys) {
        $before[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $Variables[$name])
    }

    try { & $Script }
    finally { foreach ($name in $before.Keys) { [Environment]::SetEnvironmentVariable($name, $before[$name]) } }
}

function Invoke-Icacls {
    icacls @args /Q | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "icacls $($args -join ' ') failed with exit code $LASTEXITCODE."
    }
}

# Lets the service's account change a folder it writes to. Its virtual account exists once the service does.
function Grant-ServiceAccess([string]$Path, [string]$Service) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    Invoke-Icacls $Path /grant "NT SERVICE\${Service}:(OI)(CI)M"
}

# Leaves a file or a folder readable only by the service, SYSTEM and administrators: it holds secrets.
function Protect-Secret([string]$Path, [string]$Service) {
    if (Test-Path $Path -PathType Container) {
        Invoke-Icacls $Path /inheritance:r /grant:r "NT SERVICE\${Service}:(OI)(CI)RX" '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F'
    }
    else {
        Invoke-Icacls $Path /inheritance:r /grant:r "NT SERVICE\${Service}:R" '*S-1-5-18:F' '*S-1-5-32-544:F'
    }
}

# The SID of an account, which outlasts a renaming.
function Get-AccountSid([string]$Account) {
    try {
        ([Security.Principal.NTAccount]$Account).Translate([Security.Principal.SecurityIdentifier]).Value
    }
    catch {
        throw "There is no account '$Account' on this machine."
    }
}

# Closes a folder, and all in it that has no rights of its own, to everybody but SYSTEM and administrators: ProgramData lets every
# user read. Those named may see what is in the folder itself, no more.
function Protect-Root([string]$Path, [string[]]$Seen) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    $grants = @($Seen | ForEach-Object { "${_}:RX" })
    Invoke-Icacls $Path /inheritance:r /grant:r @grants '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F'
}

# Lets the service's account read a folder and what is in it.
function Grant-ServiceRead([string]$Path, [string]$Service) {
    Invoke-Icacls $Path /grant "NT SERVICE\${Service}:(OI)(CI)RX"
}

# The folder of the API's key: the service makes the key there, and whoever may read it may use the API. Files in it take its
# rights on, so another key is readable to the same people. Those let in before stay.
function Set-KeyFolder([string]$Path, [string]$Service, [string]$UserSid) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    Invoke-Icacls $Path /inheritance:r /grant:r "NT SERVICE\${Service}:(OI)(CI)M" "*${UserSid}:(OI)(CI)RX" '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F'
}

# A program on this session's PATH or where winget puts portable programs, which a new install has not added yet.
function Find-WingetProgram([string]$FileName) {
    $command = Get-Command $FileName -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $command) {
        return $command.Source
    }

    foreach ($folder in @((Join-Path $env:ProgramFiles 'WinGet'), (Join-Path $env:LOCALAPPDATA 'Microsoft' 'WinGet'))) {
        $found = Get-ChildItem -Path $folder -Recurse -Filter $FileName -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $found) {
            return $found.FullName
        }
    }

    return $null
}

function Install-WingetPackage([string]$Id) {
    Write-Host "Installing $Id through winget..."
    winget install --id $Id --exact --scope machine --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
    if ($LASTEXITCODE -ne 0) {
        throw "winget could not install $Id (exit code $LASTEXITCODE)."
    }
}

function Copy-Program([string]$Source, [string]$Target, [string[]]$Keep = @()) {
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    $exclude = if ($Keep.Count -gt 0) { @('/XD') + $Keep } else { @() }
    robocopy $Source $Target /MIR /NFL /NDL /NJH /NJS /NP @exclude | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "Copying $Source to $Target failed (robocopy exit code $LASTEXITCODE)."
    }

    $global:LASTEXITCODE = 0
}

# Changes the machine's PATH through the registry, where entries such as %SystemRoot% stay as they are written.
function Edit-MachinePath([scriptblock]$Edit) {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
    try {
        $before = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
        $after = @(& $Edit @($before -split ';' | Where-Object { $_ })) -join ';'
        if (-not $after) { throw 'The PATH of the machine would be empty; it is left as it was.' }
        if ($after -eq $before) { return }
        $key.SetValue('Path', $after, 'ExpandString')
    }
    finally { $key.Dispose() }

    # Setting any variable tells running programs, such as the desktop, to read them again.
    [Environment]::SetEnvironmentVariable('AGENTSWARM_PATH_CHANGED', $null, 'Machine')
}

function Add-MachinePath([string]$Folder) {
    Edit-MachinePath { param($entries) $entries; if ($entries -notcontains $Folder) { $Folder } }
}

function Remove-MachinePath([string]$Folder) {
    Edit-MachinePath { param($entries) $entries | Where-Object { $_ -ne $Folder } }
}

# The version deploy/publish.ps1 stamped on a program: its product version, the commit after a '+'.
function Get-ProgramVersion([string]$Program) {
    (Get-Item $Program).VersionInfo.ProductVersion
}

function Set-EventSource([string]$Source) {
    if (-not [Diagnostics.EventLog]::SourceExists($Source)) {
        [Diagnostics.EventLog]::CreateEventSource($Source, 'Application')
    }
}

function Remove-EventSource([string]$Source) {
    if ([Diagnostics.EventLog]::SourceExists($Source)) {
        [Diagnostics.EventLog]::DeleteEventSource($Source)
    }
}

function Remove-Folders([string[]]$Folders) {
    foreach ($folder in $Folders) {
        if (Test-Path $folder) {
            Remove-Item $folder -Recurse -Force
        }
    }
}

# Calls the script block once a second until it returns true, failing with the message after the timeout.
function Wait-Until([scriptblock]$Condition, [int]$Seconds, [string]$Message) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ($true) {
        try {
            if (& $Condition) {
                return
            }
        }
        catch {
            # Not there yet.
        }

        if ((Get-Date) -gt $deadline) {
            throw $Message
        }

        Start-Sleep -Seconds 1
    }
}
