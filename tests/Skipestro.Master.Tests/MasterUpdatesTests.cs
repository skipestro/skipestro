using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.HerdrMods;
using Skipestro.Master.Updates;
using Skipestro.Messaging.Releases;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;

namespace Skipestro.Master.Tests;

public sealed class MasterUpdatesTests : IAsyncLifetime
{
    private readonly TestRelease _release = new("2.0.0");
    private readonly MasterOptions _options = new();
    private readonly HttpClient _http = new();
    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MasterUpdatesTests() => _options.Releases.Source = _release.Folder;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        _http.Dispose();
        _release.Dispose();
    }

    [Fact]
    public async Task Newer_release_is_told_of()
    {
        using var updates = Create("1.0.0+abc");
        await updates.LookAsync(Ct);

        Assert.Equal(new MasterUpdateView("1.0.0+abc", "2.0.0", null, HerdrMod.Revision), updates.View());
    }

    [Fact]
    public async Task Nothing_is_told_of_without_a_newer_release_that_can_be_trusted()
    {
        Assert.Null(await ProblemAsync("2.0.0+abc"));

        using var other = new TestRelease("2.0.0");
        Assert.Contains("not signed", await ProblemAsync("1.0.0", other.Trust), StringComparison.Ordinal);

        _options.Releases.Source = "http://releases.example/skipestro";
        Assert.Contains("over https", await ProblemAsync("1.0.0"), StringComparison.Ordinal);

        _options.Releases.Source = "";
        Assert.Null(await ProblemAsync("1.0.0"));
    }

    [Fact]
    public async Task What_the_master_is_told_goes_before_its_settings_and_outlives_a_restart()
    {
        using var newer = new TestRelease("3.0.0");
        using (var updates = Create("1.0.0", newer.Trust))
        {
            await updates.SetSourceAsync(newer.Folder, Ct);
            await updates.LookAsync(Ct);
            Assert.Equal("3.0.0", updates.View().Available);

            // Forgotten at once, not only at the next look.
            await updates.SetSourceAsync(null, Ct);
            Assert.Null(updates.View().Available);
        }

        // Told that there is nowhere to look, it does not go by the settings.
        Assert.Null(await ProblemAsync("1.0.0"));
    }

    [Fact]
    public async Task New_source_is_looked_at_without_waiting_for_the_next_time()
    {
        _options.Releases.Source = null;
        using var updates = Create("1.0.0");
        await updates.StartAsync(Ct);
        await updates.SetSourceAsync(_release.Folder, Ct);

        while (updates.View().Available is null)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal("2.0.0", updates.View().Available);
        await updates.StopAsync(Ct);
    }

    private async Task<string?> ProblemAsync(string current, ReleaseTrust? trust = null)
    {
        using var updates = Create(current, trust);
        await updates.LookAsync(Ct);
        Assert.Null(updates.View().Available);
        return updates.View().Problem;
    }

    private MasterUpdates Create(string current, ReleaseTrust? trust = null) => new(
        _database.Database, Options.Create(_options), trust ?? _release.Trust, _http, NullLogger<MasterUpdates>.Instance)
    {
        Current = current,
    };
}
