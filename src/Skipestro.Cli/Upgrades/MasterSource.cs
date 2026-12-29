namespace Skipestro.Cli.Upgrades;

/// <summary>Keeps the master looking for newer versions where this person's command takes them from.</summary>
/// <param name="masterVersion">What the master answers, null if it does not.</param>
/// <param name="tell">Has the master look at an address, or nowhere.</param>
internal sealed class MasterSource(
    ITerminal terminal, CliSettings settings, HttpClient http, Func<CancellationToken, Task<string?>> masterVersion, Func<string?, CancellationToken, Task> tell)
{
    /// <summary>
    /// Tells the master the source in use, or that there is none it could read. It never fails: what it goes with is done, and
    /// the next upgrade tells the master again.
    /// </summary>
    public async Task TellAsync(CancellationToken cancellationToken)
    {
        // There may be none on this machine.
        if (await masterVersion(cancellationToken) is null)
        {
            return;
        }

        try
        {
            await tell(settings.ReadSource() is { } source ? new ReleaseSource(source, http).ForMaster : null, cancellationToken);
        }
        catch (CliException ex)
        {
            terminal.Write($"The master still looks for newer versions where it did before: {ex.Message}");
        }
    }
}
