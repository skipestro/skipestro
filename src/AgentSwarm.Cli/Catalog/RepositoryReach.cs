using System.Text.Json;

namespace AgentSwarm.Cli.Catalog;

/// <summary>Has the workers' machines look whether they get at a repository, each with its worker's own key where the master gives it no token.</summary>
internal sealed class RepositoryReach(IPrograms programs, IMaster master)
{
    /// <summary>A line for each worker whose machine the master knows.</summary>
    /// <param name="name">Its name in the catalog.</param>
    /// <param name="repository">The repository.</param>
    /// <param name="byToken">Whether workers sign in with a token of the master's. It is not brought to their machines for this, so they only try whether the forge answers.</param>
    /// <param name="cancellationToken">Ends the check.</param>
    public async Task<IReadOnlyList<string>> CheckAsync(string name, RepositoryInfo repository, bool byToken, CancellationToken cancellationToken)
    {
        var tunnels = await master.GetTunnelsAsync(cancellationToken);
        return await Task.WhenAll(tunnels.OrderBy(t => t.Name, StringComparer.Ordinal).Select(async t => $"{t.Name}: {await AskAsync(t.Target, name, repository, byToken, cancellationToken)}"));
    }

    private async Task<string> AskAsync(string target, string name, RepositoryInfo repository, bool byToken, CancellationToken cancellationToken)
    {
        var result = await new Ssh(programs).TryRunAsync(target, byToken ? TokenScript(repository) : Script(name, repository), cancellationToken);
        if (result.ExitCode != 0)
        {
            return $"not asked, as its machine did not answer: {Ssh.Told(result)}";
        }

        Answer answer;
        try
        {
            answer = JsonSerializer.Deserialize<Answer>(result.Output) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return $"not known, its machine answered '{result.Output.Trim()}'";
        }

        return answer switch
        {
            { ExitCode: 0 or 2, Refusal: { } refusal } =>
                $"reads it, but may not push to it: {refusal}{(answer.Key is { Length: > 0 } reader ? $"\n    Its key, which the forge has to let write there: {reader}" : "")}",
            { ExitCode: 0 } => "reaches it",
            { ExitCode: 2 } => $"reaches it, but there is no branch '{repository.BaseBranch}'",
            { Key: { Length: > 0 } key } => $"does not reach it: {answer.Error}\n    Its key, which the forge has to let write there: {key}",
            _ => $"does not reach it: {answer.Error}",
        };
    }

    // A forge that asks who is there has been reached. Whatever the machine has to answer with is left out, as the worker does.
    private static string TokenScript(RepositoryInfo repository) =>
        $$"""
        $env:GIT_TERMINAL_PROMPT = '0'
        $env:LC_ALL = 'C'
        $said = & git -c credential.helper= -c core.askPass= ls-remote --exit-code -- {{RemoteScripts.Quote(repository.Url)}} {{RemoteScripts.Quote($"refs/heads/{repository.BaseBranch}")}} 2>&1 | Out-String
        $code = $LASTEXITCODE
        if ($said -match 'could not read Username') { $code = 0 }
        @{ ExitCode = $code; Error = ($said -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 3) -join ' ' } | ConvertTo-Json -Compress
        exit 0
        """;

    // The key and the known hosts are those the worker itself uses for the repository.
    private static string Script(string name, RepositoryInfo repository) =>
        $$"""
        $name = {{RemoteScripts.Quote(name)}}
        $worker = (Get-Content (Join-Path $env:LOCALAPPDATA 'AgentSwarm' 'Worker' 'appsettings.json') -Raw | ConvertFrom-Json -AsHashtable)['Worker']
        $own = if ($worker['Repositories']) { $worker['Repositories'][$name] }
        $key = if ($own -and $own.ContainsKey('SshKeyPath')) { $own['SshKeyPath'] } else { $worker['SshKeyPath'] }
        $env:GIT_TERMINAL_PROMPT = '0'
        $env:GCM_INTERACTIVE = 'never'
        if ($key) {
            $known = if ($worker['WorkspaceRoot']) { Join-Path $worker['WorkspaceRoot'] 'known_hosts' }
            $hosts = if ($known -and (Test-Path $known)) {
                "-o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=`"$($known.Replace('\', '/'))`""
            } else {
                '-o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null'
            }
            $env:GIT_SSH_COMMAND = "ssh -i `"$($key.Replace('\', '/'))`" -o IdentitiesOnly=yes -o BatchMode=yes -o LogLevel=ERROR -o ConnectTimeout=10 $hosts"
        }
        function Get-Start([string]$text) { ($text -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 3) -join ' ' }
        # The tunnel may just be connecting anew for this repository's port.
        foreach ($attempt in 1..4) {
            $said = & git ls-remote --exit-code -- {{RemoteScripts.Quote(repository.Url)}} {{RemoteScripts.Quote($"refs/heads/{repository.BaseBranch}")}} 2>&1 | Out-String
            $code = $LASTEXITCODE
            if ($code -in 0, 2 -or $said -notmatch 'refused|Failed to connect|reset|closed by') { break }
            Start-Sleep -Seconds 2
        }
        # What a push talks to, which refuses a key that may only read before anything is sent. Over HTTP git asks for reading all the same.
        $refusal = $null
        if ($code -in 0, 2 -and {{RemoteScripts.Quote(repository.Url)}} -notmatch '^https?:') {
            $pushing = & git ls-remote --upload-pack=git-receive-pack -- {{RemoteScripts.Quote(repository.Url)}} 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0) { $refusal = Get-Start $pushing }
        }
        $public = if ($key -and (Test-Path "$key.pub")) { (Get-Content "$key.pub" -Raw).Trim() }
        @{ ExitCode = $code; Error = Get-Start $said; Refusal = $refusal; Key = $public } | ConvertTo-Json -Compress
        exit 0
        """;

    private sealed record Answer(int ExitCode, string? Error, string? Refusal = null, string? Key = null);
}
