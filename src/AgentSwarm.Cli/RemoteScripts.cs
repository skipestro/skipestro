namespace AgentSwarm.Cli;

/// <summary>
/// The PowerShell that runs on the worker's machine, as its user. Whatever goes into a script goes in as a quoted
/// string.
/// </summary>
internal static class RemoteScripts
{
    public const string DefaultAuthorizedKeys = "(Join-Path $HOME '.ssh' 'authorized_keys')";

    /// <summary>
    /// What the master's key may do there: have ports of localhost forwarded, and run the script that starts, stops and updates the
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
        $running = Get-Process AgentSwarm.Worker -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Path } |
            Where-Object { $_.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
        # Beside the version in use there may be one before it, or one that is ready for a change.
        $last = Get-ChildItem (Join-Path $root 'versions') -Directory -ErrorAction SilentlyContinue |
            Where-Object Name -NotLike '*.partial' | Sort-Object CreationTimeUtc | Select-Object -Last 1
        $folder = $running ? (Split-Path $running) : $last ? $last.FullName : (Join-Path $root 'app')
        $program = Join-Path $folder 'AgentSwarm.Worker.exe'
        $settings = Join-Path $root 'appsettings.json'
        $key = Join-Path $root 'ssh' 'id_ed25519.pub'
        $installed = (Test-Path $program) -and (Test-Path $settings)
        $worker = $installed ? (Get-Content $settings -Raw | ConvertFrom-Json).Worker : $null
        $natsKey = $worker.NatsKeyPath ? $worker.NatsKeyPath : $worker.DatabasePath ? (Join-Path (Split-Path $worker.DatabasePath) 'nats.key') : $null
        [ordered]@{
            User = [Environment]::UserName
            # Listed even where the session does not use the membership.
            Administrator = [bool]((whoami /groups) -match 'S-1-5-32-544\b')
            ComputerName = $env:COMPUTERNAME
            WorkerId = $worker.Id
            WorkerVersion = $installed ? (Get-Item $program).VersionInfo.ProductVersion : $null
            WorkerRunning = [bool]$running
            Controlled = Test-Path (Join-Path $root 'control.ps1')
            WorkerKey = (Test-Path $key) ? (Get-Content $key -Raw).Trim() : $null
            NatsKey = ($natsKey -and (Test-Path "$natsKey.pub")) ? (Get-Content "$natsKey.pub" -Raw).Trim() : $null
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
    bool Controlled = false,
    string? NatsKey = null);
