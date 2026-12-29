using Dapper;
using Microsoft.Extensions.Options;
using Skipestro.HerdrMods;
using Skipestro.Messaging;
using Skipestro.Messaging.Releases;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Updates;

/// <summary>
/// Looks for releases newer than this master, to tell of them. Installing one is for <c>skipestro upgrade</c>: whoever got hold
/// of the master must not be able to replace programs of the machine.
/// </summary>
public sealed class MasterUpdates(
    SqliteDatabase database,
    IOptions<MasterOptions> options,
    ReleaseTrust trust,
    HttpClient http,
    ILogger<MasterUpdates> logger) : BackgroundService
{
    private static readonly Found Nothing = new(null, null);

    private readonly SemaphoreSlim _told = new(0);
    private volatile Found _found = Nothing;

    internal string Current { get; init; } = NodeVersion.Current;

    /// <summary>What <c>GET /update</c> tells.</summary>
    public MasterUpdateView View()
    {
        var found = _found;
        return new MasterUpdateView(Current, found.Version, found.Problem, HerdrMod.Revision);
    }

    /// <summary>Has newer versions looked for there from now on, whatever the settings say.</summary>
    /// <param name="source">An address as <see cref="ReleaseFeed.IsAddress"/> wants it; null for nowhere.</param>
    public async Task SetSourceAsync(string? source, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "INSERT INTO release_source (id, source) VALUES (1, @source) ON CONFLICT (id) DO UPDATE SET source = excluded.source", new { source });

        // What was found belongs to the place before. A look there that is still going on is followed by one at the new place.
        _found = Nothing;
        _told.Release();
    }

    public override void Dispose()
    {
        _told.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await LookAsync(stoppingToken);
                await _told.WaitAsync(options.Value.Releases.CheckInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The master stops.
        }
    }

    internal async Task LookAsync(CancellationToken cancellationToken)
    {
        if (await ReadSourceAsync(cancellationToken) is not { } source)
        {
            _found = Nothing;
            return;
        }

        string? problem = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var manifest = await new ReleaseFeed(source, http).ReadAsync(trust, limit.Token);
            _found = new Found(SemVersion.IsOlder(Current, manifest.Version) ? manifest.Version.Split('+')[0] : null, null);
            return;
        }
        catch (ReleaseException ex)
        {
            problem = ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            problem = $"{source} did not answer.";
        }

        if (_found.Problem != problem)
        {
            logger.LogWarning("Could not look for a newer release: {Problem}", problem);
        }

        _found = new Found(null, problem);
    }

    /// <summary>What the master was told, else what its settings say; null for nowhere.</summary>
    private async Task<string?> ReadSourceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var told = (await connection.QueryAsync<string?>("SELECT source FROM release_source")).ToList();
        var source = told.Count > 0 ? told[0] : options.Value.Releases.Source;
        return string.IsNullOrWhiteSpace(source) ? null : source;
    }

    private sealed record Found(string? Version, string? Problem);
}

/// <param name="Source">An address with releases; null for nowhere.</param>
public sealed record ReleaseSourceRequest(string? Source);

/// <summary>The master's version and the newer one there is.</summary>
/// <param name="Problem">What is wrong with looking for a newer version.</param>
/// <param name="ModRevision">What the mod in Herdr is to be at.</param>
public sealed record MasterUpdateView(string Current, string? Available, string? Problem, string ModRevision);
