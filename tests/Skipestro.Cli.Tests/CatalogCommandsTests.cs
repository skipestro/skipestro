using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Skipestro.Cli.Catalog;

namespace Skipestro.Cli.Tests;

public sealed class CatalogCommandsTests : IDisposable
{
    private readonly FakeTerminal _terminal = new();
    private readonly FakeCatalogMaster _master = new();
    private readonly LocalMachine _machine = new();
    private readonly FakeMaster _workers;
    private readonly CatalogCommands _commands;
    private readonly string _folder = Directory.CreateTempSubdirectory("cli-catalog").FullName;

    public CatalogCommandsTests()
    {
        _workers = new FakeMaster(new FakeMachine());
        _machine.LocalAppData = _folder;
        _commands = new CatalogCommands(_terminal, _master, new RepositoryReach(_machine, _workers));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // Git writes its objects read-only.
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Forge_is_added_with_a_token_that_is_asked_for_and_tried()
    {
        _master.Forges.Clear();
        _terminal.Answer = "https://forge.example";
        _terminal.Secret = "secret";

        await _commands.AddForgeAsync("main", null, null, null, null, null, "bot@forge", Ct);

        Assert.Equal("forge main forgejo https://forge.example secret https://forge.example bot@forge", Assert.Single(_master.Changes));
        Assert.Contains(_terminal.Lines, l => l.Contains("can write to 2 repositories", StringComparison.Ordinal));
        Assert.DoesNotContain(_terminal.Lines, l => l.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Forge_that_refuses_the_token_is_told_of()
    {
        _master.ForgeError = "Forgejo answered 401";

        await _commands.EditForgeAsync("main", null, "wrong", null, null, null, Ct);

        Assert.Equal("Saved the forge 'main', but the master cannot use it yet: Forgejo answered 401", _terminal.Lines[^1]);
    }

    [Fact]
    public async Task Another_address_asks_for_the_token_anew_and_another_token_for_nothing()
    {
        _terminal.Interactive = false;
        await _commands.EditForgeAsync("main", null, "other", null, null, null, Ct);
        Assert.Equal("forge main forgejo https://forge.example other  ", _master.Changes[^1]);

        var refused = await Assert.ThrowsAsync<CliException>(() => _commands.EditForgeAsync("main", "https://new.example", null, null, null, null, Ct));

        Assert.Contains("--token-file", refused.Message, StringComparison.Ordinal);
        Assert.Single(_master.Changes);
    }

    [Fact]
    public async Task Whom_commits_are_by_is_changed_without_the_token()
    {
        _terminal.Interactive = false;

        await _commands.EditForgeAsync("main", null, null, null, null, "7+bot@users.example", Ct);

        Assert.Equal("forge main forgejo https://forge.example   7+bot@users.example", Assert.Single(_master.Changes));
    }

    [Fact]
    public async Task Forge_is_signed_in_to_as_an_app_with_its_key()
    {
        _terminal.Interactive = false;
        _master.Forges.Clear();

        await _commands.AddForgeAsync("hub", "github", "https://github.com", null, new AppSignIn("42", "key"), "bot", "bot@forge", Ct);
        Assert.Equal("forge hub github https://github.com key app 42 bot bot@forge", _master.Changes[^1]);
        await Assert.ThrowsAsync<CliException>(() => _commands.AddForgeAsync("other", "github", "https://github.com", null, new AppSignIn(null, "key"), "bot", "bot@forge", Ct));

        // Another key of the same app needs no id; another address needs the key.
        _master.Forges["hub"] = new ForgeInfo("github", "https://github.com", true, "bot", "bot@forge", "42");
        await _commands.EditForgeAsync("hub", null, null, new AppSignIn(null, "new"), null, null, Ct);
        Assert.Equal("forge hub github https://github.com new app 42  ", _master.Changes[^1]);
        var refused = await Assert.ThrowsAsync<CliException>(() => _commands.EditForgeAsync("hub", "https://hub.example", null, null, null, null, Ct));
        Assert.Contains("--app-key-file", refused.Message, StringComparison.Ordinal);

        await _commands.ListForgesAsync(Ct);
        Assert.Contains(_terminal.Lines, l => l.Contains("configured, app 42", StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_of_forges_has_the_kinds_that_are_not_configured()
    {
        _master.ForgeTypes.Add("github");
        _master.Forges["old"] = new ForgeInfo("forgejo", "https://old.example", true);

        await _commands.ListForgesAsync(Ct);

        Assert.Equal(["FORGE  TYPE     STATE           COMMITS BY       ADDRESS", "main   forgejo  configured      Bot <bot@forge>  https://forge.example", "old    forgejo  configured      not set          https://old.example", "-      github   not configured"], _terminal.Lines);
    }

    [Fact]
    public async Task Repositories_are_chosen_from_those_of_the_forge_that_the_catalog_lacks()
    {
        _terminal.Chosen["Repositories"] = ["team/docs"];

        await _commands.AddRepositoryAsync(null, new RepositoryOptions(Requires: ["docker"]), check: false, Ct);

        Assert.Equal([new Choice("team/docs")], Assert.Single(_terminal.Lists));
        Assert.Equal("repository docs ssh://git@forge/team/docs.git trunk  main team/docs [docker]", Assert.Single(_master.Changes));
    }

    [Fact]
    public async Task Repository_named_on_the_command_line_takes_what_is_missing_from_the_forge()
    {
        _terminal.Interactive = false;

        await _commands.AddRepositoryAsync("manual", new RepositoryOptions(Project: "team/docs", BaseBranch: "develop"), check: false, Ct);
        await _commands.AddRepositoryAsync(null, new RepositoryOptions(Url: "git@elsewhere:team/tool.git"), check: false, Ct);

        Assert.Equal(
            ["repository manual ssh://git@forge/team/docs.git develop  main team/docs []", "repository tool git@elsewhere:team/tool.git main    []"],
            _master.Changes);
        var unknown = await Assert.ThrowsAsync<CliException>(() => _commands.AddRepositoryAsync(null, new RepositoryOptions(Project: "team/ghost"), false, Ct));
        Assert.Contains("cannot write to 'team/ghost'", unknown.Message, StringComparison.Ordinal);
        var there = await Assert.ThrowsAsync<CliException>(() => _commands.AddRepositoryAsync("app", new RepositoryOptions(Url: "x"), false, Ct));
        Assert.Contains("repository edit app", there.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Edit_changes_only_what_is_given_and_an_empty_value_clears()
    {
        await _commands.EditRepositoryAsync("app", new RepositoryOptions(BaseBranch: "develop"), check: false, Ct);
        await _commands.EditRepositoryAsync("app", new RepositoryOptions(BranchTemplate: "", Forge: "", Requires: [""]), check: false, Ct);

        Assert.Equal(
            ["repository app ssh://git@forge/team/app.git develop x/{slug} main team/app [docker]", "repository app ssh://git@forge/team/app.git main    []"],
            _master.Changes);
    }

    [Fact]
    public async Task Workspace_is_made_of_repositories_chosen_from_lists_or_given()
    {
        _master.Repositories["api"] = new RepositoryInfo("x", "main");
        _terminal.One["Root"] = "app";
        _terminal.Chosen["Members"] = ["api"];
        await _commands.AddWorkspaceAsync("shop", new WorkspaceOptions(), Ct);

        _terminal.Interactive = false;
        await _commands.AddWorkspaceAsync("other", new WorkspaceOptions("app", ["api=services/api"], ["docker"]), Ct);

        Assert.Equal(["workspace shop app api=api []", "workspace other app api=services/api [docker]"], _master.Changes);
        await Assert.ThrowsAsync<CliException>(() => _commands.AddWorkspaceAsync("third", new WorkspaceOptions(), Ct));
    }

    [Fact]
    public async Task Project_holds_what_is_chosen_from_lists_or_given()
    {
        await _commands.ListProjectsAsync(Ct);
        Assert.Equal("There are no projects.", Assert.Single(_terminal.Lines));

        _master.Repositories["api"] = new RepositoryInfo("x", "main");
        _master.Workspaces["shop"] = new WorkspaceInfo("app", new Dictionary<string, string>());
        _master.Projects = new() { ["Online shop"] = new ProjectEntry(["api"], ["shop"]) };
        _terminal.Chosen["Repositories"] = ["app"];
        await _commands.EditProjectAsync("Online shop", null, null, Ct);

        _terminal.Interactive = false;
        await _commands.EditProjectAsync("Online shop", null, [""], Ct);
        await _commands.AddProjectAsync("Tools", ["app", "api"], null, Ct);

        Assert.Equal(["project Online shop [app] [shop]", "project Online shop [api] []", "project Tools [app,api] []"], _master.Changes);
        await Assert.ThrowsAsync<CliException>(() => _commands.AddProjectAsync("Third", null, null, Ct));
        await Assert.ThrowsAsync<CliException>(() => _commands.AddProjectAsync("Online shop", ["app"], null, Ct));
    }

    [Fact]
    public async Task Nothing_is_removed_without_a_yes()
    {
        _terminal.Interactive = false;

        await Assert.ThrowsAsync<CliException>(() => _commands.RemoveRepositoryAsync("app", yes: false, Ct));
        await _commands.RemoveRepositoryAsync("app", yes: true, Ct);

        Assert.Equal("remove repository app", Assert.Single(_master.Changes));
    }

    [Fact]
    public async Task Worker_s_machine_tells_whether_it_gets_at_a_repository_and_its_branch()
    {
        var remote = await RemoteAndWorkerAsync();

        _master.Repositories["app"] = new RepositoryInfo(remote, "main");
        await _commands.CheckRepositoryAsync("app", Ct);
        Assert.Equal("  w1: reaches it", _terminal.Lines[^1]);

        _master.Repositories["app"] = new RepositoryInfo(remote, "trunk");
        await _commands.CheckRepositoryAsync("app", Ct);
        Assert.Equal("  w1: reaches it, but there is no branch 'trunk'", _terminal.Lines[^1]);

        _master.Repositories["app"] = new RepositoryInfo(Path.Combine(_folder, "ghost.git"), "main");
        await _commands.CheckRepositoryAsync("app", Ct);
        Assert.StartsWith("  w1: does not reach it: ", _terminal.Lines[^1], StringComparison.Ordinal);
        Assert.EndsWith("ssh-ed25519 AAAAworker", _terminal.Lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Key_that_may_only_read_a_repository_is_told_of()
    {
        var remote = await RemoteAndWorkerAsync();
        _master.Repositories["app"] = new RepositoryInfo($"git@forge:{remote.Replace('\\', '/')}", "main");

        // An ssh that runs what git asks of the forge right here.
        var ssh = Path.Combine(_folder, "ssh");
        _machine.Ssh = ssh;
        const string Forge = "#!/bin/sh\nfor last; do :; done\n";
        await File.WriteAllTextAsync(ssh, $"{Forge}exec sh -c \"$last\"\n", Ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ssh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await _commands.CheckRepositoryAsync("app", Ct);
        Assert.Equal("  w1: reaches it", _terminal.Lines[^1]);

        await File.WriteAllTextAsync(ssh, $"{Forge}case \"$last\" in *receive-pack*) echo 'ERROR: marked as read only.' >&2; exit 1;; esac\nexec sh -c \"$last\"\n", Ct);
        await _commands.CheckRepositoryAsync("app", Ct);
        Assert.StartsWith("  w1: reads it, but may not push to it: ERROR: marked as read only.", _terminal.Lines[^1], StringComparison.Ordinal);
        Assert.EndsWith("ssh-ed25519 AAAAworker", _terminal.Lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repository_that_workers_get_tokens_for_is_tried_without_what_their_machines_have()
    {
        var remote = await RemoteAndWorkerAsync();
        using var forge = new HttpListener();
        var url = $"http://localhost:{FreePort()}/";
        forge.Prefixes.Add(url);
        forge.Start();
        var asking = Task.Run(
            async () =>
            {
                var request = await forge.GetContextAsync();
                request.Response.StatusCode = 401;
                request.Response.AddHeader("WWW-Authenticate", "Basic realm=forge");
                request.Response.Close();
            },
            Ct);
        var reach = new RepositoryReach(_machine, _workers);

        // To be asked who one is means that the forge can be reached.
        Assert.Equal(["w1: reaches it"], await reach.CheckAsync("app", new RepositoryInfo($"{url}team/app.git", "main"), byToken: true, Ct));
        await asking;
        Assert.Equal(["w1: reaches it, but there is no branch 'trunk'"], await reach.CheckAsync("app", new RepositoryInfo(remote, "trunk"), byToken: true, Ct));
        Assert.StartsWith(
            "w1: does not reach it: ",
            Assert.Single(await reach.CheckAsync("app", new RepositoryInfo(Path.Combine(_folder, "ghost.git"), "main"), byToken: true, Ct)),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "The app is suspended.", "The master gets no token for the workers: The app is suspended.")]
    public async Task Check_of_a_repository_by_HTTPS_tells_when_the_forge_gives_the_master_no_token(bool given, string? error, params string[] told)
    {
        _master.Repositories["app"] = new RepositoryInfo("https://forge.example/team/app.git", "main", Forge: "main", Project: "team/app");
        _master.Token = new GitTokenInfo(given, error);

        await _commands.CheckRepositoryAsync("app", Ct);

        Assert.Equal([.. told, "Checking access from the workers...", "  no workers yet"], _terminal.Lines);
    }

    [Fact]
    public void Address_is_read_from_the_command_line()
    {
        var option = new Option<Uri>("--master") { CustomParser = CatalogCommandLine.Address };
        var command = new RootCommand { option };

        Assert.Equal(new Uri("http://localhost:15080"), command.Parse(["--master", "http://localhost:15080"]).GetValue(option));
        Assert.Contains("is not an address", Assert.Single(command.Parse(["--master", "here"]).Errors).Message, StringComparison.Ordinal);
    }

    /// <summary>A repository with a commit on <c>main</c>, and a worker with a key.</summary>
    private async Task<string> RemoteAndWorkerAsync()
    {
        var remote = Path.Combine(_folder, "remote");
        await GitAsync("init", "--quiet", remote);
        await GitAsync("-C", remote, "symbolic-ref", "HEAD", "refs/heads/main");
        await GitAsync("-C", remote, "-c", "user.name=a", "-c", "user.email=a@b", "commit", "--quiet", "--allow-empty", "-m", "x");
        var worker = Directory.CreateDirectory(Path.Combine(_folder, "Skipestro", "Worker")).FullName;
        var key = Path.Combine(_folder, "key");
        await File.WriteAllTextAsync(key + ".pub", "ssh-ed25519 AAAAworker\n", Ct);
        await File.WriteAllTextAsync(
            Path.Combine(worker, "appsettings.json"), System.Text.Json.JsonSerializer.Serialize(new { Worker = new { SshKeyPath = key } }), Ct);
        await _workers.SaveTunnelAsync("w1", "agent@laptop", [], [], Ct);
        return remote;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task GitAsync(params string[] arguments)
    {
        var result = await new SystemPrograms().RunAsync("git", arguments, Ct);
        Assert.True(result.ExitCode == 0, result.Error);
    }

    /// <summary>A worker's machine that is this one: what ssh is to run there runs here.</summary>
    private sealed class LocalMachine : IPrograms
    {
        public string LocalAppData { get; set; } = "";

        /// <summary>
        /// What git runs in place of the machine's ssh. It is named to git by its path: git.exe of Git for Windows may put the folder
        /// with its own ssh before all others on the PATH.
        /// </summary>
        public string? Ssh { get; set; }

        public Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Assert.Equal("ssh", program);
            var git = Ssh is null
                ? ""
                : $$"""
                  function git {
                      $env:GIT_SSH_COMMAND = $env:GIT_SSH_COMMAND -replace '^ssh ', {{RemoteScripts.Quote($"\"{Ssh.Replace('\\', '/')}\" ")}}
                      & (Get-Command git -CommandType Application -TotalCount 1) @args
                  }

                  """;
            var script = $"$env:LOCALAPPDATA = {RemoteScripts.Quote(LocalAppData)}\n{git}{Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1].Split(' ')[^1]))}";
            return new SystemPrograms().RunAsync(
                "pwsh", ["-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], cancellationToken);
        }

        public Task<ProgramResult> RunWithInputAsync(string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeCatalogMaster : ICatalogMaster
    {
        public Dictionary<string, ForgeInfo> Forges { get; } = new() { ["main"] = new("forgejo", "https://forge.example", true, "Bot", "bot@forge") };

        public Dictionary<string, RepositoryInfo> Repositories { get; } =
            new() { ["app"] = new("ssh://git@forge/team/app.git", "main", "x/{slug}", "main", "team/app", ["docker"]) };

        public Dictionary<string, WorkspaceInfo> Workspaces { get; } = [];

        /// <summary>None from a master that knows no projects.</summary>
        public Dictionary<string, ProjectEntry>? Projects { get; set; }

        public List<string> ForgeTypes { get; } = ["forgejo"];

        public List<string> Changes { get; } = [];

        public string? ForgeError { get; set; }

        public Task<CatalogInfo> GetCatalogAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CatalogInfo(Repositories, Workspaces, Forges, ForgeTypes, Projects));

        public Task<IReadOnlyList<ProjectInfo>> GetProjectsAsync(string forge, CancellationToken cancellationToken) =>
            ForgeError is null
                ? Task.FromResult<IReadOnlyList<ProjectInfo>>([new("team/app", "ssh://git@forge/team/app.git", "main"), new("team/docs", "ssh://git@forge/team/docs.git", "trunk")])
                : throw new CliException(ForgeError);

        /// <summary>What the forge gives the master for workers; without it nobody is to ask.</summary>
        public GitTokenInfo? Token { get; set; }

        public Task<GitTokenInfo> TryGitTokenAsync(string repository, CancellationToken cancellationToken) =>
            Task.FromResult(Token ?? throw new NotSupportedException());

        public Task SaveForgeAsync(string name, string type, string url, string? token, string? appId, string? authorName, string? authorEmail, CancellationToken cancellationToken) =>
            Note($"forge {name} {type} {url} {token}{(appId is null ? "" : $" app {appId}")} {authorName} {authorEmail}");

        public Task SaveRepositoryAsync(string name, RepositoryInfo repository, CancellationToken cancellationToken) =>
            Note($"repository {name} {repository.Url} {repository.BaseBranch} {repository.BranchTemplate} {repository.Forge} {repository.Project} [{string.Join(',', repository.Requires ?? [])}]");

        public Task SaveWorkspaceAsync(string name, WorkspaceInfo workspace, CancellationToken cancellationToken) =>
            Note($"workspace {name} {workspace.Root} {string.Join(',', workspace.Members.Select(m => $"{m.Key}={m.Value}"))} [{string.Join(',', workspace.Requires ?? [])}]");

        public Task SaveProjectAsync(string name, ProjectEntry project, CancellationToken cancellationToken) =>
            Note($"project {name} [{string.Join(',', project.Repositories)}] [{string.Join(',', project.Workspaces)}]");

        public Task RemoveProjectAsync(string name, CancellationToken cancellationToken) => Note($"remove project {name}");

        public Task RemoveForgeAsync(string name, CancellationToken cancellationToken) => Note($"remove forge {name}");

        public Task RemoveRepositoryAsync(string name, CancellationToken cancellationToken) => Note($"remove repository {name}");

        public Task RemoveWorkspaceAsync(string name, CancellationToken cancellationToken) => Note($"remove workspace {name}");

        private Task Note(string change)
        {
            Changes.Add(change);
            return Task.CompletedTask;
        }
    }
}
