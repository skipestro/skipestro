namespace AgentSwarm.Cli;

/// <summary>
/// The PowerShell that runs on the worker's machine, as its user. Whatever goes into a script goes in as a quoted
/// string.
/// </summary>
internal static class RemoteScripts
{
    public const string DefaultAuthorizedKeys = "(Join-Path $HOME '.ssh' 'authorized_keys')";

    /// <summary>
    /// What the master's key may do there: have ports of localhost forwarded, and run the script that starts and stops the
    /// worker, whatever command it asks for. A connection from there (<c>ssh -L</c>) needs a port to be allowed to, so it
    /// is one nobody listens on. The path is from the home folder, where sshd starts, so it needs no quotes.
    /// </summary>
    public const string KeyOptions =
        "restrict,port-forwarding,permitlisten=\"127.0.0.1:*\",permitopen=\"127.0.0.1:1\","
        + "command=\"pwsh -NoProfile -NonInteractive -File AppData/Local/AgentSwarm/Worker/control.ps1\"";

    /// <summary>Writes a <see cref="RemoteMachine"/> as JSON.</summary>
    public const string Inspect =
        """
        $root = Join-Path $env:LOCALAPPDATA 'AgentSwarm' 'Worker'
        # Without this file the worker is from before it could change its version by itself.
        $current = Join-Path $root 'current'
        $updates = Test-Path $current
        $folder = $updates ? (Join-Path $root 'versions' (Get-Content $current -Raw).Trim()) : (Join-Path $root 'app')
        $program = Join-Path $folder 'AgentSwarm.Worker.exe'
        $settings = Join-Path $root 'appsettings.json'
        $key = Join-Path $root 'ssh' 'id_ed25519.pub'
        $installed = (Test-Path $program) -and (Test-Path $settings)
        [ordered]@{
            User = [Environment]::UserName
            # Listed even where the session does not use the membership.
            Administrator = [bool]((whoami /groups) -match 'S-1-5-32-544\b')
            ComputerName = $env:COMPUTERNAME
            WorkerId = $installed ? (Get-Content $settings -Raw | ConvertFrom-Json).Worker.Id : $null
            WorkerVersion = $installed ? (Get-Item $program).VersionInfo.ProductVersion : $null
            WorkerRunning = [bool](Get-Process AgentSwarm.Worker -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) })
            UpdatesItself = $updates
            Controlled = Test-Path (Join-Path $root 'control.ps1')
            WorkerKey = (Test-Path $key) ? (Get-Content $key -Raw).Trim() : $null
        } | ConvertTo-Json -Compress
        """;

    /// <summary>Lets the key in for no more than <see cref="KeyOptions"/>, in place of any line that lets it in already.</summary>
    public static string AddKey(string publicKey, string authorizedKeys = DefaultAuthorizedKeys) =>
        $$"""
        $path = {{authorizedKeys}}
        $key = {{Quote(KeyOf(publicKey))}}
        $line = {{Quote($"{KeyOptions} {publicKey}")}}
        New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
        $before = @(if (Test-Path $path) { Get-Content $path })
        if ($before -cnotcontains $line) {
            $after = @($before | Where-Object { -not $_.Contains($key) }) + $line
            Set-Content -Path $path -Value $after -Encoding utf8NoBOM
        }
        """;

    /// <summary>Takes the key out again; the other lines stay as they are.</summary>
    public static string RemoveKey(string publicKey, string authorizedKeys = DefaultAuthorizedKeys) =>
        $$"""
        $path = {{authorizedKeys}}
        $key = {{Quote(KeyOf(publicKey))}}
        if (Test-Path $path) {
            $before = @(Get-Content $path)
            $after = @($before | Where-Object { -not $_.Contains($key) })
            if ($after.Count -ne $before.Count) { Set-Content -Path $path -Value $after -Encoding utf8NoBOM }
        }
        """;

    public static string Quote(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <summary>The key itself, without its type and comment.</summary>
    private static string KeyOf(string publicKey) =>
        publicKey.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var key, ..]
            ? key
            : throw new CliException($"'{publicKey}' is not a public SSH key.");
}

/// <summary>What is found on a worker's machine.</summary>
internal sealed record RemoteMachine(
    string User,
    bool Administrator,
    string ComputerName,
    string? WorkerId,
    string? WorkerVersion,
    bool WorkerRunning,
    string? WorkerKey,
    bool UpdatesItself = false,
    bool Controlled = false);
