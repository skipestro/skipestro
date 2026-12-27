using System.Diagnostics;
using AgentSwarm.Messaging.Sqlite;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>
/// The master's own SSH key for the tunnels, made when it is first needed. It lies beside the database, in a folder only
/// the master's account and administrators can read; only its public half is ever given out.
/// </summary>
public sealed class TunnelKey(SqliteDatabase database, IOptions<MasterOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Where the key and the known host keys lie.</summary>
    public string Folder { get; } = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database.FilePath))!, "tunnels");

    public string PrivateKeyPath => Path.Combine(Folder, "id_ed25519");

    /// <summary>The public key, as a line of <c>authorized_keys</c>; makes the key if there is none yet.</summary>
    public async Task<string> GetPublicKeyAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(PrivateKeyPath))
            {
                // Closed before the key is in it: ssh refuses a key that others can read.
                PrivateFolder.Create(Folder);
                await GenerateAsync(cancellationToken);
            }

            return (await File.ReadAllTextAsync(PrivateKeyPath + ".pub", cancellationToken)).Trim();
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();

    private async Task GenerateAsync(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(TunnelOptions.Program(options.Value.Tunnels.SshKeygenCommand, "ssh-keygen"))
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-q", "-t", "ed25519", "-N", "", "-C", "agentswarm-master", "-f", PrivateKeyPath })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start ssh-keygen.");
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"ssh-keygen failed with exit code {process.ExitCode}: {error.Trim()}");
        }
    }
}
