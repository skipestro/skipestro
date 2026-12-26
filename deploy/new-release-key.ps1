#Requires -Version 7.0
<#
.SYNOPSIS
    Makes the key releases are signed with.

.DESCRIPTION
    The private half stays on the machine that builds releases, outside the repository; publish.ps1 signs with it. The
    public half goes into the repository and into every build, which then installs only what is signed with this key.

    Keep a copy of the private half: without it no installed node accepts an update any more, and each has to be
    installed by hand once with a build that knows a new key.
#>
[CmdletBinding()]
param(
    [string]$PrivateKey = (Join-Path $HOME '.agentswarm' 'release-key.pem'),

    [string]$PublicKey = (Join-Path $PSScriptRoot '..' 'src' 'AgentSwarm.Messaging' 'release-key.pub.pem')
)

$ErrorActionPreference = 'Stop'
if (Test-Path $PrivateKey) {
    throw "There is a key already: $PrivateKey. Installed nodes trust it, so it is not replaced."
}

New-Item -ItemType Directory -Force -Path (Split-Path $PrivateKey) | Out-Null
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    # Closed to others before the key is in it.
    New-Item -ItemType File -Path $PrivateKey | Out-Null
    icacls $PrivateKey /inheritance:r /grant:r "${env:USERDOMAIN}\${env:USERNAME}:F" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The access to $PrivateKey could not be limited (exit code $LASTEXITCODE)." }
    Set-Content -Path $PrivateKey -Value $key.ExportPkcs8PrivateKeyPem()
    Set-Content -Path $PublicKey -Value $key.ExportSubjectPublicKeyInfoPem()
}
finally { $key.Dispose() }

Write-Host "Private key: $PrivateKey (keep a copy in a safe place)"
Write-Host "Public key:  $(Resolve-Path $PublicKey) (commit it)"
