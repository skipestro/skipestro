#Requires -Version 5.1
<#
.SYNOPSIS
    Prepares a Windows machine for the node installers: winget, Git for Windows, PowerShell 7, the Docker client and
    WSL, for all its users.

.DESCRIPTION
    Needs administrator rights, on this machine or on another one over SSH. It runs in the Windows PowerShell every
    machine has. Running it again installs only what is missing or does not work.

    winget comes from its latest release on GitHub (about 300 MB) and is provisioned for the machine: a new user gets
    it at the first sign-in to the desktop, an existing one may have to sign in again. Git, PowerShell and docker.exe
    come through winget and need no such sign-in. After installing them the script restarts the SSH server, which
    otherwise gives new sessions the old PATH; programs already running keep the old one until they are restarted.

    WSL is installed without a Linux distribution, since each user has distributions of their own: the one with
    Docker in it comes with the worker (deploy/install-herdr-worker.ps1 -Docker). WSL may need a restart of the
    machine, which the script asks for and leaves to you.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File deploy/install-prerequisites.ps1

.EXAMPLE
    pwsh deploy/install-prerequisites.ps1 -Target admin@laptop
#>
[CmdletBinding()]
param(
    # Another machine to prepare, as ssh takes it (user@host), its user an administrator; left out, this one.
    [string]$Target,

    # Install the latest winget even if the machine has one that works; the rest is left alone.
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell downloads many times slower while it draws the progress.
$ProgressPreference = 'SilentlyContinue'

if ($Target) {
    $name = "agentswarm-prerequisites-$([Guid]::NewGuid().ToString('N')).ps1"
    $arguments = if ($Force) { '-Force' } else { '' }
    # The script goes through ssh's input rather than scp, so that a password is asked for once. The command is
    # encoded, so that neither shell on the way takes the quotes apart. The script lies in the administrator's
    # profile: TEMP may be a folder of the whole machine, where any user could change it before it runs.
    $command = @"
`$ProgressPreference = 'SilentlyContinue'
`$script = Join-Path `$HOME '$name'
[IO.File]::WriteAllText(`$script, [Console]::In.ReadToEnd())
try { powershell -NoProfile -ExecutionPolicy Bypass -File `$script $arguments }
finally { Remove-Item `$script }
exit `$LASTEXITCODE
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    Write-Host "Connecting to $Target..."
    Get-Content $PSCommandPath -Raw | ssh $Target "powershell -NoProfile -OutputFormat Text -EncodedCommand $encoded"
    if ($LASTEXITCODE -ne 0) {
        throw "Preparing $Target failed (exit code $LASTEXITCODE)."
    }

    return
}

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this as administrator: $env:USERNAME has no administrator rights in this session."
}

# What is downloaded and run here, by winget too, stays out of reach of other users, wherever the machine's TEMP is.
$env:TEMP = $env:TMP = Join-Path $env:LOCALAPPDATA 'Temp'
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null

$package = 'Microsoft.DesktopAppInstaller'
$family = "${package}_8wekyb3d8bbwe"
$architecture = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }

# The winget.exe provisioned for all users. Windows itself may provision an App Installer too old to contain winget,
# and a user may have a newer one of their own, so neither the package's presence nor any winget.exe will do.
function Find-ProvisionedWinget {
    $provisioned = Get-AppxProvisionedPackage -Online | Where-Object DisplayName -EQ $package | Select-Object -First 1
    if (-not $provisioned) { return $null }

    $manifest = [Environment]::ExpandEnvironmentVariables($provisioned.InstallLocation)
    if (-not (Test-Path -LiteralPath $manifest)) { return $null }

    # A bundle has a version of its own; its manifest names the versions of the application inside, of which there
    # may be several for one architecture, not all of them unpacked.
    $applications = ([xml](Get-Content -LiteralPath $manifest -Raw)).Bundle.Packages.Package |
        Where-Object { $_.Type -eq 'application' -and $_.Architecture -eq $architecture }
    foreach ($application in $applications) {
        $winget = Join-Path $env:ProgramFiles "WindowsApps\${package}_$($application.Version)_${architecture}__8wekyb3d8bbwe\winget.exe"
        if (Test-Path -LiteralPath $winget) { return $winget }
    }

    return $null
}

function Save-ReleaseFile($Release, [string]$Pattern, [string]$Folder) {
    $asset = $Release.assets | Where-Object name -Like $Pattern | Select-Object -First 1
    if (-not $asset) { throw "The winget release $($Release.tag_name) has no file '$Pattern'." }

    Write-Host "Downloading $($asset.name) ($([Math]::Ceiling($asset.size / 1MB)) MB)..."
    $path = Join-Path $Folder $asset.name
    Invoke-WebRequest $asset.browser_download_url -OutFile $path -UseBasicParsing

    if ($asset.digest -ne "sha256:$((Get-FileHash $path -Algorithm SHA256).Hash)") {
        throw "The checksum of $($asset.name) does not match the one GitHub gives."
    }

    return $path
}

function Install-Winget {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $release = Invoke-RestMethod 'https://api.github.com/repos/microsoft/winget-cli/releases/latest' -UseBasicParsing

    $folder = Join-Path ([IO.Path]::GetTempPath()) "agentswarm-winget-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $folder | Out-Null
    try {
        $bundle = Save-ReleaseFile $release "$family.msixbundle" $folder
        $license = Save-ReleaseFile $release '*_License1.xml' $folder
        $archive = Save-ReleaseFile $release 'DesktopAppInstaller_Dependencies.zip' $folder

        Expand-Archive $archive (Join-Path $folder 'dependencies')
        $dependencies = @(Get-ChildItem (Join-Path $folder "dependencies\$architecture") -File |
            Where-Object Extension -In '.appx', '.msix' | ForEach-Object FullName)
        if ($dependencies.Count -eq 0) { throw "The winget release $($release.tag_name) has no dependencies for $architecture." }

        Write-Host "Installing winget $($release.tag_name) for all users..."
        # Without the regions Windows provisions a package only if the start layout pins it.
        Add-AppxProvisionedPackage -Online -PackagePath $bundle -DependencyPackagePath $dependencies -LicensePath $license -Regions 'all' | Out-Null
    }
    finally {
        Remove-Item $folder -Recurse -Force
    }
}

# Asks for a package rather than for the version: over SSH winget may start and still not reach its source.
function Test-Winget([string]$Program) {
    # What a program writes to stderr must not end the script.
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Program show --id Git.Git --exact --source winget --accept-source-agreements --disable-interactivity 2>&1
        if ($LASTEXITCODE -eq 0) { return $true }
        Write-Host "$Program failed with exit code ${LASTEXITCODE}:"
        $output | Select-Object -Last 5 | Out-String | Write-Host
    }
    catch {
        Write-Host "$Program did not start: $_"
    }

    return $false
}

# The winget.exe that works in this session, the user's own or the one given.
function Find-WorkingWinget([string]$Provisioned) {
    # Provisioning reaches a user at a sign-in; whoever runs this gets winget now, where the session allows it.
    $alias = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
    if (-not (Get-Item -LiteralPath $alias -ErrorAction SilentlyContinue)) {
        try { Add-AppxPackage -RegisterByFamilyName -MainPackage $family }
        catch { Write-Host "winget could not be registered for $env:USERNAME in this session: $($_.Exception.Message)" }
    }

    foreach ($program in $alias, $Provisioned) {
        if ((Get-Item -LiteralPath $program -ErrorAction SilentlyContinue) -and (Test-Winget $program)) { return $program }
    }

    return $null
}

# A program on the machine's PATH, which every user has, unlike the PATH of the administrator running this.
function Find-MachineProgram([string]$FileName) {
    foreach ($folder in ([Environment]::GetEnvironmentVariable('PATH', 'Machine') -split ';')) {
        if ($folder -and (Test-Path (Join-Path $folder $FileName) -PathType Leaf)) { return Join-Path $folder $FileName }
    }

    return $null
}

# PowerShell 7.7 and later come only as MSIX packages, which are registered user by user and are missing from the
# machine's PATH. 7.6, supported long-term, is the last with an installer for the whole machine.
function Get-PowerShellVersion([string]$Winget) {
    $output = & $Winget show --id Microsoft.PowerShell --exact --source winget --versions --accept-source-agreements --disable-interactivity
    if ($LASTEXITCODE -ne 0) { throw "winget could not list the versions of PowerShell (exit code $LASTEXITCODE)." }

    $version = $output |
        Where-Object { $_ -match '^\s*7\.6\.[\d.]+\s*$' } | ForEach-Object { [version]$_.Trim() } | Sort-Object -Descending | Select-Object -First 1
    if (-not $version) { throw 'winget offers no PowerShell 7.6.' }
    return "$version"
}

function Install-MachineProgram([string]$Winget, [string]$Id, [string]$FileName, [string[]]$Options = @()) {
    Write-Host "Installing $Id for all users..."
    & $Winget install --id $Id --exact --source winget --scope machine @Options --silent --accept-package-agreements --accept-source-agreements --disable-interactivity |
        Out-Host
    if ($LASTEXITCODE -ne 0) { throw "winget could not install $Id (exit code $LASTEXITCODE)." }

    $program = Find-MachineProgram $FileName
    if (-not $program) { throw "winget installed $Id, but $FileName is not on the machine's PATH." }

    # winget unpacks a portable package in the administrator's temporary folder and moves its files into place with that
    # folder's permissions, so other users may not run them. Reset, they inherit from Program Files again.
    $file = Get-Item -LiteralPath $program
    if ($file.LinkType -eq 'SymbolicLink') {
        icacls (Split-Path @($file.Target)[0]) /reset /t /q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not let other users run $program (icacls exit code $LASTEXITCODE)." }
    }

    Write-Host "Installed ${Id}: $program"
}

# Asked of the files and Windows rather than of wsl.exe: the one Windows comes with offers to install WSL and waits.
function Test-Wsl {
    (Test-Path "$env:ProgramFiles\WSL\wsl.exe") -and
        (Get-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform).State -eq 'Enabled'
}

# Returns whether the machine has to restart before WSL works.
function Install-Wsl {
    Write-Host 'Installing WSL...'
    # Its messages are UTF-16 otherwise, unreadable over SSH.
    $env:WSL_UTF8 = '1'
    # Not through winget, whose package is registered user by user.
    wsl.exe --install --no-distribution --web-download | Out-Host
    $exitCode = $LASTEXITCODE
    if (Test-Wsl) { return $false }
    if ("$((Get-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform).State)" -eq 'EnablePending') { return $true }
    throw "WSL could not be installed (exit code $exitCode). Try 'wsl --install --no-distribution' in a desktop session."
}

$working = $null
$winget = Find-ProvisionedWinget
if ($winget -and -not $Force) {
    Write-Host "winget is already installed for all users: $winget"
    $working = Find-WorkingWinget $winget
    # Windows may hold winget without the packages it depends on; its release brings them along.
    if (-not $working) { Write-Host 'It does not work in this session, so it is installed again with its dependencies.' }
}

if (-not $working) {
    Install-Winget
    $winget = Find-ProvisionedWinget
    if (-not $winget) { throw 'Windows accepted the winget package, but winget.exe was not found for all users.' }
    Write-Host "Installed winget for all users: $winget"
    $working = Find-WorkingWinget $winget
}

if ($working) {
    Write-Host "winget works in this session: $working"
}
else {
    Write-Warning 'winget is installed but does not work in this session. Try again in a desktop session of this machine.'
}

$missing = @()
foreach ($name in 'git.exe', 'pwsh.exe', 'docker.exe') {
    $program = Find-MachineProgram $name
    if ($program) { Write-Host "$name is already installed for all users: $program" }
    else { $missing += $name }
}

if ($missing) {
    if (-not $working) { throw "Without a working winget $($missing -join ' and ') cannot be installed." }

    if ($missing -contains 'git.exe') { Install-MachineProgram $working 'Git.Git' 'git.exe' }
    if ($missing -contains 'docker.exe') { Install-MachineProgram $working 'Docker.DockerCLI' 'docker.exe' }
    if ($missing -contains 'pwsh.exe') {
        Install-MachineProgram $working 'Microsoft.PowerShell' 'pwsh.exe' @('--version', (Get-PowerShellVersion $working), '--installer-type', 'wix')
    }
}

$restart = $false
try {
    if (Test-Wsl) { Write-Host 'WSL is already installed.' }
    else { $restart = Install-Wsl }
}
finally {
    # Last, since this may be running in one of its sessions, and even without WSL: the next run finds the programs
    # installed and would not do it.
    if ($missing -and (Get-Service sshd -ErrorAction SilentlyContinue).Status -eq 'Running') {
        Write-Host 'Restarting the SSH server, so that new sessions find the programs...'
        Restart-Service sshd
    }
}

if ($restart) { Write-Warning 'Restart the machine to finish installing WSL; the rest is ready.' }
else { Write-Host 'The machine is ready.' }
# Not the exit code of a winget that did not run: whatever is needed is there.
exit 0
