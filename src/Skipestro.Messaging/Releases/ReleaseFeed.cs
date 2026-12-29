namespace Skipestro.Messaging.Releases;

/// <summary>
/// Where releases of the whole of Skipestro are found: a folder, as deploy/publish.ps1 writes it, or an address that serves
/// the same files, or a repository on GitHub, whose newest release it then is. What comes from there is trusted for its
/// signature alone.
/// </summary>
public sealed class ReleaseFeed(string source, HttpClient http)
{
    private readonly GitHubReleases? _gitHub = GitHubReleases.At(source, http);

    // Of the release on GitHub that was found first, so that all files are of the same one.
    private string? _address;

    /// <summary>Whether releases are taken from there over the network: with https, or http on localhost.</summary>
    public static bool IsAddress(string source) => Uri.TryCreate(source, UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback));

    /// <summary>The release there now.</summary>
    /// <exception cref="ReleaseException">There is none, or none to be trusted.</exception>
    public async Task<ReleaseManifest> ReadAsync(ReleaseTrust trust, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trust);
        await using var manifest = new MemoryStream();
        await using var signature = new MemoryStream();
        await CopyAsync(ReleaseManifest.FileName, manifest, cancellationToken);
        await CopyAsync(ReleaseManifest.SignatureName, signature, cancellationToken);
        return trust.Read(manifest.ToArray(), System.Text.Encoding.ASCII.GetString(signature.ToArray()));
    }

    /// <summary>Fetches a file of the release into a folder and compares it there with what the manifest says.</summary>
    public async Task<string> DownloadAsync(ReleaseManifest manifest, string name, string folder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var file = manifest.Find(name) ?? throw new ReleaseException($"The release has no {name}.");
        var path = Path.Combine(folder, name);
        await using (var target = File.Create(path))
        {
            await CopyAsync(name, target, cancellationToken);
        }

        await ReleaseTrust.CheckAsync(file, path, cancellationToken);
        return path;
    }

    private async Task CopyAsync(string name, Stream target, CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out var address) || address.IsFile)
            {
                await using var file = File.OpenRead(Path.Combine(source, name));
                await file.CopyToAsync(target, cancellationToken);
                return;
            }

            if (!IsAddress(source))
            {
                throw new ReleaseException($"Releases are taken from a folder or over https, not from {source}.");
            }

            _address ??= _gitHub is null ? source.TrimEnd('/') : _gitHub.Address(await _gitHub.LatestAsync(cancellationToken));
            using var response = await http.GetAsync(new Uri($"{_address}/{name}"), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await response.Content.CopyToAsync(target, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            throw new ReleaseException($"Could not read {name} of the release in {source}: {ex.Message}");
        }
    }
}
