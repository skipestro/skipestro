#Requires -Version 7
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Sets up OpenSSH Server on this machine for key sign-in from the local network, e.g. as a herdr remote host.

.DESCRIPTION
    - Asks for the local account to sign in as and for the client's public key, and checks both before changing
      anything.
    - Installs OpenSSH Server unless the sshd service already exists. Offers Microsoft's winget package where the Windows
      feature cannot be installed, e.g. because of WSUS or disabled Windows Update, or is too old, as on Windows 10.
    - Starts sshd and makes it start with Windows.
    - Limits the OpenSSH inbound firewall rules to the local subnet on Private networks.
    - Creates the account when it does not exist: a standard user whose password, asked for here, never expires.
    - Authorizes the key for the account. sshd reads one shared file, administrators_authorized_keys, for all
      members of Administrators, so a key added for one administrator can sign in as any of them.
    - Lets nobody else in, and nobody with a password: only the accounts this script was run for, with a key. Whoever
      else signs in to this machine over SSH, an administrator included, has to be added the same way.
    - Has sshd close a connection within a minute once the other side is gone. The ports forwarded through it stay taken
      until then, and an AgentSwarm worker here would reach nobody through them.

    Safe to re-run: use it again to add another client's key or another account.

.PARAMETER UserName
    The local account to sign in as. Asked for when omitted, with agent as the default.

.PARAMETER PublicKey
    The client's public key line (the content of its id_ed25519.pub). Asked for when omitted.

.PARAMETER MsiPath
    Install from this downloaded Win32-OpenSSH MSI instead of the Windows feature, for machines where neither the
    feature nor winget is available.

.EXAMPLE
    pwsh -File setup-ssh-server.ps1
#>
[CmdletBinding()]
param(
    [string] $UserName,
    [string] $PublicKey,
    [string] $MsiPath
)

$ErrorActionPreference = 'Stop'

$AdministratorsSid = 'S-1-5-32-544'
$UsersSid = 'S-1-5-32-545'

# The first with permitlisten, by which `agentswarm worker add` restricts the master's key; sshd ignores a key with an
# option it does not know.
$OldestSshd = [version] '7.8'
# The feature of Windows builds before this one is OpenSSH 7.7.
$FirstBuildWithNewerFeature = 20348

# Returns the local account, or $null when there is none; throws when the name cannot be used to sign in.
function Resolve-Account([string] $Name) {
    # Not -Name: it accepts wildcards.
    $Account = Get-LocalUser | Where-Object Name -EQ $Name
    if ($Account -and -not $Account.Enabled) { throw "The account $Name is disabled." }
    if (-not $Account -and $Name -notmatch '^[A-Za-z0-9_]([A-Za-z0-9_.-]{0,18}[A-Za-z0-9_-])?$') {
        throw 'A new account name can have up to 20 letters, digits, dots, hyphens and underscores.'
    }
    $Account
}

function Read-NewPassword([string] $Name) {
    while ($true) {
        $Password = Read-Host "New password for $Name" -AsSecureString
        if ($Password.Length -eq 0) { Write-Warning 'The password cannot be empty.'; continue }
        $Repeat = Read-Host 'Repeat the password' -AsSecureString
        if ((ConvertFrom-SecureString $Password -AsPlainText) -ceq (ConvertFrom-SecureString $Repeat -AsPlainText)) {
            return $Password
        }
        Write-Warning 'The passwords do not match.'
    }
}

function Get-AccountGroupSid([string] $Name) {
    foreach ($Group in ([ADSI] "WinNT://$env:COMPUTERNAME/$Name,user").Groups()) {
        $Sid = [byte[]] $Group.GetType().InvokeMember('objectSid', 'GetProperty', $null, $Group, $null)
        [Security.Principal.SecurityIdentifier]::new($Sid, 0).Value
    }
}

# Uses ADSI because New-LocalUser fails to load in some PowerShell 7 versions.
function New-StandardUser([string] $Name, [securestring] $Password) {
    $User = ([ADSI] "WinNT://$env:COMPUTERNAME,computer").Create('User', $Name)
    $User.SetPassword((ConvertFrom-SecureString $Password -AsPlainText))
    $User.SetInfo()
    $User.RefreshCache()
    $User.Put('UserFlags', [int] $User.Get('UserFlags') -bor 0x10000) # The password never expires
    $User.SetInfo()

    if ($UsersSid -notin (Get-AccountGroupSid $Name)) {
        $Group = [Security.Principal.SecurityIdentifier]::new($UsersSid).Translate([Security.Principal.NTAccount]).Value
        ([ADSI] "WinNT://$env:COMPUTERNAME/$($Group.Split('\')[-1]),group").Add($User.Path)
    }
}

# Returns the profile directory, creating the profile when the account has never signed in. A directory made by hand
# would not do: Windows would then create the profile under another name.
function Get-ProfileDirectory([string] $Name, [string] $Sid) {
    $Key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$Sid"
    if (-not (Test-Path -LiteralPath $Key)) {
        $Native = Add-Type -PassThru -Namespace SshSetup -Name Profile -MemberDefinition @'
[DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
public static extern int CreateProfile(string sid, string userName, System.Text.StringBuilder path, uint length);
'@
        $Path = [Text.StringBuilder]::new(260)
        $Result = $Native::CreateProfile($Sid, $Name, $Path, $Path.Capacity)
        if ($Result -ne 0) { throw ('Could not create the profile of {0} (0x{1:x8}).' -f $Name, $Result) }
    }
    (Get-ItemProperty -LiteralPath $Key).ProfileImagePath
}

function Test-KeyInFile([string] $File, [string] $Blob) {
    if (-not (Test-Path -LiteralPath $File)) { return $false }
    [bool] (Get-Content -LiteralPath $File | Where-Object { ($_ -split '\s+') -ccontains $Blob })
}

# Adds the key to an authorized_keys file that only the given SIDs can access; sshd ignores the file otherwise.
function Add-AuthorizedKey([string] $File, $Key, [string[]] $Sids) {
    if (Test-KeyInFile $File $Key.Blob) {
        Write-Host "The key is already in $File"
    } else {
        $Existing = @(if (Test-Path -LiteralPath $File) { Get-Content -LiteralPath $File })
        Set-Content -LiteralPath $File -Value ($Existing + $Key.Line) -Encoding utf8NoBOM
        Write-Host "The key is added to $File"
    }

    $Grants = $Sids | ForEach-Object { "*${_}:F" }
    foreach ($Arguments in @('/setowner', "*$AdministratorsSid"), @('/reset'), (@('/inheritance:r', '/grant') + $Grants)) {
        icacls.exe $File @Arguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not set the permissions of $File (icacls exit code $LASTEXITCODE)." }
    }
}

# Returns the text of sshd_config with a block of our own that lets in the account, besides those the block has already,
# and closes lost connections.
function Add-AllowedUser([string] $Config, [string] $Name) {
    $Begin = '# Begin setup-ssh-server.ps1'
    $End = '# End setup-ssh-server.ps1'
    $Block = "(?ms)^$([regex]::Escape($Begin))\r?\n(?<Lines>.*?)^$([regex]::Escape($End))\r?\n?"

    # sshd compares names in lower case. A space would separate two names; ? stands for any one character.
    $Users = @($Name.ToLowerInvariant() -replace '\s', '?')
    if ($Config -match $Block -and $Matches.Lines -match '(?m)^AllowUsers (?<Users>[^\r\n]+)') {
        $Users = @($Matches.Users.Trim() -split '\s+') + $Users | Select-Object -Unique
    }

    # At the top: sshd takes the first value it reads, and lines after a Match apply to that Match only.
    $Lines = @(
        $Begin
        'PasswordAuthentication no'
        'AuthenticationMethods publickey'
        "AllowUsers $($Users -join ' ')"
        'ClientAliveInterval 15'
        'ClientAliveCountMax 3'
        $End
    )
    ($Lines -join "`r`n") + "`r`n" + ($Config -replace $Block)
}

# Changes the configuration of the running sshd, unless sshd would refuse the new one.
function Limit-SshAccess([string] $File, [string] $Name) {
    $Before = Get-Content -LiteralPath $File -Raw
    $After = Add-AllowedUser $Before $Name
    if ($After -ceq $Before) { return }

    $Sshd = Get-SshdPath
    Set-Content -LiteralPath $File -Value $After -NoNewline -Encoding utf8NoBOM
    & $Sshd -t -f $File
    if ($LASTEXITCODE -ne 0) {
        Set-Content -LiteralPath $File -Value $Before -NoNewline -Encoding utf8NoBOM
        throw "sshd refuses the new $File (exit code $LASTEXITCODE), so the old one is back: passwords still work."
    }
    Restart-Service sshd
}

# Parses a public key line; throws when it is not a complete OpenSSH public key.
function ConvertFrom-PublicKey([string] $Line) {
    $Line = $Line.Trim()
    if ($Line -match 'PRIVATE KEY') { throw 'This is a private key. Paste the content of the .pub file instead.' }
    if ($Line -notmatch '^(?<Type>ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh\.com|sk-ecdsa-sha2-nistp256@openssh\.com) (?<Blob>[A-Za-z0-9+/]+=*)( [^\r\n]*)?$') {
        throw 'Not an OpenSSH public key. Expected one line such as: ssh-ed25519 AAAA... comment'
    }
    $Type = $Matches.Type
    $Blob = $Matches.Blob

    try { $Bytes = [Convert]::FromBase64String($Blob) } catch { throw 'The key is damaged or cut off.' }

    # The blob is a sequence of length-prefixed fields, the first being the key type. A cut-off key does not
    # end exactly at a field boundary.
    $Fields = [Collections.Generic.List[byte[]]]::new()
    $Offset = 0
    while ($Offset -lt $Bytes.Length) {
        if ($Offset + 4 -gt $Bytes.Length) { throw 'The key is damaged or cut off.' }
        $Length = [Buffers.Binary.BinaryPrimitives]::ReadUInt32BigEndian([byte[]] $Bytes[$Offset..($Offset + 3)])
        $Offset += 4
        if ($Length -eq 0 -or $Offset + $Length -gt $Bytes.Length) { throw 'The key is damaged or cut off.' }
        $Fields.Add([byte[]] $Bytes[$Offset..($Offset + $Length - 1)])
        $Offset += $Length
    }
    if ($Fields.Count -lt 2 -or [Text.Encoding]::ASCII.GetString($Fields[0]) -ne $Type) {
        throw 'The key is damaged or cut off.'
    }

    $Hash = [Security.Cryptography.SHA256]::HashData($Bytes)
    [pscustomobject]@{
        Line        = $Line
        Blob        = $Blob
        Fingerprint = 'SHA256:' + [Convert]::ToBase64String($Hash).TrimEnd('=')
    }
}

# The version in what sshd.exe says of itself, such as OpenSSH_7.7p1 for Windows, or $null.
function ConvertTo-SshVersion([string] $Text) {
    if ($Text -match 'OpenSSH_(?:for_Windows_)?(\d+\.\d+)') { [version] $Matches[1] }
}

function Get-SshdPath {
    (Get-CimInstance Win32_Service -Filter "Name='sshd'").PathName -replace '^"([^"]+)".*$', '$1'
}

function Test-SshdVersion {
    $Text = (Get-Item -LiteralPath (Get-SshdPath)).VersionInfo.ProductVersion
    $Version = ConvertTo-SshVersion $Text
    if ($Version -and $Version -lt $OldestSshd) {
        Write-Warning @"
The SSH server is $Text. An AgentSwarm worker on this machine needs $OldestSshd or later. To replace it, run these, then this
script again; restart Windows after the first if it says so:
  Remove-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
  winget install --id Microsoft.OpenSSH.Preview --exact --source winget
"@
    }
}

# Returns $false when winget is missing or the user declines; throws when the installation fails.
function Install-WithWinget {
    if (-not (Get-Command winget.exe -ErrorAction Ignore)) {
        Write-Warning 'winget is not available.'
        return $false
    }

    Write-Host "Microsoft's OpenSSH package can be installed from GitHub with winget instead. This bypasses Windows"
    Write-Host 'Update and WSUS, and updates then come from winget: winget upgrade --id Microsoft.OpenSSH.Preview'
    if ((Read-Host 'Install it with winget? [y/N]').Trim() -notin 'y', 'yes') { return $false }

    # winget verifies the installer's SHA256 and asks for its source agreements itself.
    winget.exe install --id Microsoft.OpenSSH.Preview --exact --source winget | Out-Host
    # 0x8a150109: installed, a restart is required.
    if ($LASTEXITCODE -notin 0, 0x8a150109) {
        throw ('winget could not install OpenSSH (exit code 0x{0:x8}).' -f $LASTEXITCODE)
    }
    return $true
}

function Install-SshServer {
    if ($MsiPath) {
        $Msi = (Resolve-Path -LiteralPath $MsiPath).ProviderPath
        Write-Host "Installing $Msi..."
        $Process = Start-Process msiexec.exe -ArgumentList '/i', "`"$Msi`"", '/qn', '/norestart' -Wait -PassThru
        $Code = $Process.ExitCode
    } else {
        $TooOld = [Environment]::OSVersion.Version.Build -lt $FirstBuildWithNewerFeature
        if ($TooOld) {
            Write-Warning "The OpenSSH Server feature of this Windows is older than $OldestSshd."
        } else {
            Write-Host 'Installing the OpenSSH Server Windows feature (can take several minutes)...'
            dism.exe /Online /Add-Capability /CapabilityName:OpenSSH.Server~~~~0.0.1.0 /NoRestart | Out-Host
            $Code = $LASTEXITCODE
        }

        # The feature comes from Windows Update. Blocked access to it fails in several ways: 0x800f0954 with WSUS,
        # 5 (access denied) when policy turns Windows Update off. So the fallback does not depend on the code.
        if ($TooOld -or $Code -notin 0, 3010) {
            if (-not $TooOld) { Write-Warning ('The Windows feature could not be installed (exit code {0}, 0x{0:x8}).' -f $Code) }
            if (-not (Install-WithWinget)) {
                throw @'
OpenSSH Server is not installed. To install it manually, download the Win64 MSI from
https://github.com/PowerShell/Win32-OpenSSH/releases and run this script again with -MsiPath <file>.
'@
            }
            $Code = 0
        }
    }

    # 3010: installed, a restart is required.
    if ($Code -notin 0, 3010) {
        throw ('OpenSSH Server installation failed with exit code {0} (0x{0:x8}).' -f $Code)
    }
    if (-not (Get-Service sshd -ErrorAction Ignore)) {
        throw 'OpenSSH Server is installed, but the sshd service is missing. Restart Windows and run this script again.'
    }
}

# All questions come first, so that a wrong answer leaves the machine untouched.
if ($UserName) {
    $Account = Resolve-Account $UserName
} else {
    while (-not $UserName) {
        $Answer = (Read-Host 'Local account to sign in as [agent]').Trim()
        if (-not $Answer) { $Answer = 'agent' }
        try {
            $Account = Resolve-Account $Answer
            $UserName = $Answer
        } catch { Write-Warning $_.Exception.Message }
    }
}
if (-not $Account) {
    Write-Host "$UserName does not exist and will be created as a standard user"
    $Password = Read-NewPassword $UserName
}

if ($PublicKey) {
    $Key = ConvertFrom-PublicKey $PublicKey
} else {
    Write-Host 'On the client, show its public key with:  Get-Content ~/.ssh/id_ed25519.pub'
    Write-Host 'If there is none, create one first with:  ssh-keygen -t ed25519'
    $Key = $null
    while (-not $Key) {
        $Answer = Read-Host 'Paste the public key (empty to cancel)'
        if (-not $Answer.Trim()) { Write-Host 'Cancelled, nothing was changed.'; exit 1 }
        try { $Key = ConvertFrom-PublicKey $Answer } catch { Write-Warning $_.Exception.Message }
    }
}
Write-Host "Client key: $($Key.Fingerprint)"

if (Get-Service sshd -ErrorAction Ignore) {
    Write-Host 'OpenSSH Server is already installed'
} else {
    Install-SshServer
}
Test-SshdVersion

# Narrow the firewall before sshd starts listening. The installers' own rules can allow any address.
$Scope = @{ Profile = 'Private'; RemoteAddress = 'LocalSubnet' }
$Rules = @(Get-NetFirewallRule -Direction Inbound | Where-Object DisplayName -Like '*OpenSSH*')
if ($Rules) {
    $Rules | Set-NetFirewallRule @Scope -Enabled True
} else {
    New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (sshd)' `
        -Direction Inbound -Protocol TCP -LocalPort 22 -Action Allow @Scope | Out-Null
}
Write-Host 'Firewall: SSH is allowed from the local subnet on Private networks'

# The first start creates %ProgramData%\ssh with the default configuration and the host keys.
Set-Service sshd -StartupType Automatic
Start-Service sshd
Write-Host 'sshd is running and starts with Windows'

if (-not $Account) {
    New-StandardUser $UserName $Password
    $Account = Resolve-Account $UserName
    Write-Host "The account $UserName is created"
}

$SshData = Join-Path $env:ProgramData 'ssh'
$AdminKeysFile = Join-Path $SshData 'administrators_authorized_keys'
$SystemSid = 'S-1-5-18'
if ($AdministratorsSid -in (Get-AccountGroupSid $UserName)) {
    Add-AuthorizedKey $AdminKeysFile $Key $AdministratorsSid, $SystemSid
} else {
    $UserSsh = Join-Path (Get-ProfileDirectory $UserName $Account.SID.Value) '.ssh'
    New-Item -ItemType Directory -Force -Path $UserSsh | Out-Null
    Add-AuthorizedKey (Join-Path $UserSsh 'authorized_keys') $Key $AdministratorsSid, $SystemSid, $Account.SID.Value

    if (Test-KeyInFile $AdminKeysFile $Key.Blob) {
        Write-Warning "This key can also sign in as an administrator. To stop that, remove it from $AdminKeysFile"
    }
}

# Only now that the key is in place, so that nobody is locked out by a failure above.
Limit-SshAccess (Join-Path $SshData 'sshd_config') $UserName
Write-Host "SSH lets in only the accounts set up with this script, with a key: $UserName is one of them"

$Networks = @(Get-NetConnectionProfile)
foreach ($Network in $Networks | Where-Object NetworkCategory -NE 'Private') {
    Write-Warning "$($Network.InterfaceAlias) is a $($Network.NetworkCategory) network, SSH is blocked there."
}
$Addresses = @(
    Get-NetIPAddress -AddressFamily IPv4 |
        Where-Object InterfaceIndex -In @($Networks | Where-Object NetworkCategory -EQ 'Private').InterfaceIndex
).IPAddress

$HostKey = Join-Path $SshData 'ssh_host_ed25519_key.pub'
if (Test-Path -LiteralPath $HostKey) {
    Write-Host "`nHost key to compare on the first connection:"
    Write-Host "  $((ConvertFrom-PublicKey (Get-Content -LiteralPath $HostKey -Raw)).Fingerprint)"
}
Write-Host "`nOn the client, check the connection with:"
foreach ($Address in $Addresses) { Write-Host "  ssh $UserName@$Address" }
