using System.Text;
using System.Text.Json;
using Skipestro.Cli.Catalog;
using Skipestro.Cli.Masters;
using Skipestro.Cli.RestorePoints;
using Skipestro.Cli.Upgrades;
using Skipestro.HerdrMods;
using Skipestro.Messaging.Releases;

namespace Skipestro.Cli.Tests;

/// <summary>A swarm of folders: the workers' script runs for real, and what an administrator does is done here.</summary>
public sealed class RestorePointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("skipestro restore ").FullName;
    private readonly FakeTerminal _terminal = new();
    private readonly Swarm _swarm;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public RestorePointTests()
    {
        _swarm = new Swarm(_root);
        Write("Cli/skipestro.exe", "1.0.0");
        Write("herdr/mods/projects/revision.txt", "old");
        Write("herdr/layouts/projects.json", """{ "view": "workers" }""");
        Write("programs/Master/Skipestro.Master.exe", "1.0.0");
        Write("data/Master/appsettings.json", JsonSerializer.Serialize(new { Master = new { DatabasePath = At("data/Master/data/master.db") }, Mark = "1.0.0" }));
        Write("data/Master/data/master.db", "tasks of 1.0.0");
        Write("data/Master/data/master.db-wal", "log of 1.0.0");
        _swarm.Add("w1");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Swarm_goes_back_wherever_it_was_cut_short()
    {
        var ran = await Create().SaveAsync(yes: true, Ct);
        Assert.Equal(["w1"], ran);
        Assert.Equal(["stop w1", "close", "open"], _swarm.Steps);
        var id = Store.Read()!.Id;

        // The calls to others: look at the machine, close the worker, the administrator's part, put the worker back.
        for (var failing = 0; failing <= 4; failing++)
        {
            Upgrade();
            _swarm.FailAt(failing);
            var commands = Create(Store.CommandOf(id));
            if (failing > 0)
            {
                await Assert.ThrowsAsync<CliException>(() => commands.RollbackAsync(yes: true, [], Ct));
                if (failing > 1)
                {
                    Assert.Contains("rollback", Assert.Throws<CliException>(commands.CheckFinished).Message, StringComparison.Ordinal);
                }
            }

            Assert.Equal(0, await commands.RollbackAsync(yes: true, [], Ct));

            commands.CheckFinished();
            Assert.Equal("1.0.0", Read("Cli/skipestro.exe"));
            Assert.False(File.Exists(At("Cli/new.txt")));
            Assert.Equal("1.0.0", Read("programs/Master/Skipestro.Master.exe"));
            Assert.Contains("1.0.0", Read("data/Master/appsettings.json"), StringComparison.Ordinal);
            Assert.Equal("tasks of 1.0.0", Read("data/Master/data/master.db"));
            Assert.Equal("log of 1.0.0", Read("data/Master/data/master.db-wal"));
            Assert.Equal("worker of 1.0.0", Read("w1/Skipestro/Worker/data/worker.db"));
            Assert.Equal(["1.0.0"], Names("w1/Skipestro/Worker/versions"));
            Assert.Equal("start of 1.0.0", Read("w1/Skipestro/Worker/start.ps1"));
            Assert.Equal(HerdrMod.Revision, Read("herdr/mods/projects/revision.txt").Trim());
            Assert.Equal("start w1", _swarm.Steps[^1]);
            Assert.Contains("empty NATS", _swarm.Steps);

            // What going back replaced is kept once, not what a second try found.
            Assert.Equal("tasks of 2.0.0", Read($"data/Master/restore-point/{Undone("data/Master/restore-point")}/master.db"));
            Assert.Equal("worker of 2.0.0", Read($"w1/Skipestro/Worker/restore-point/{Undone("w1/Skipestro/Worker/restore-point")}/worker.db"));
        }
    }

    [Fact]
    public async Task Nothing_is_closed_while_a_worker_cannot_go_along()
    {
        _swarm.Add("w2");
        _swarm.State["w1"] = "Busy";
        Assert.Contains("w1: it has a task", await RefusedAsync(), StringComparison.Ordinal);

        _swarm.State["w1"] = "Idle";
        _swarm.Version["w1"] = "0.9.0+abc";
        Assert.Contains("w1: it is still at version 0.9.0", await RefusedAsync(), StringComparison.Ordinal);

        _swarm.Version["w1"] = "1.0.0+abc";
        _swarm.Unreachable.Add("agent@w1");
        _swarm.Unreachable.Add("agent@w2");
        var both = await RefusedAsync();
        Assert.Contains("w1: agent@w1 gave no answer", both, StringComparison.Ordinal);
        Assert.Contains("w2: agent@w2 gave no answer", both, StringComparison.Ordinal);

        _swarm.Unreachable.Clear();
        await Create().SaveAsync(yes: true, Ct);
        _swarm.Steps.Clear();
        _swarm.Unreachable.Add("agent@w2");
        var back = await Assert.ThrowsAsync<CliException>(() => Create(Store.CommandOf(Store.Read()!.Id)).RollbackAsync(yes: true, [], Ct));
        Assert.Contains("w2: agent@w2 gave no answer", back.Message, StringComparison.Ordinal);
        _swarm.Unreachable.Clear();
        _swarm.State["w1"] = "Busy";
        back = await Assert.ThrowsAsync<CliException>(() => Create(Store.CommandOf(Store.Read()!.Id)).RollbackAsync(yes: true, [], Ct));
        Assert.Contains("w1: it has a task", back.Message, StringComparison.Ordinal);
        Assert.Empty(_swarm.Steps);
        Assert.Null(Store.Read()!.Rollback);
    }

    [Fact]
    public async Task Workers_start_again_and_an_earlier_point_stays_if_there_is_to_be_none()
    {
        await Create().StartAsync(await Create().SaveAsync(yes: true, Ct));
        var first = Store.Read()!.Id;
        _swarm.Steps.Clear();

        _swarm.Waiting = "worker-w1";
        var refused = await Assert.ThrowsAsync<CliException>(() => Create().SaveAsync(yes: true, Ct));

        Assert.Contains("worker-w1", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["stop w1", "close", "open", "start w1"], _swarm.Steps);
        Assert.Equal(first, Store.Read()!.Id);
        Assert.Equal([first], Names("data/Master/restore-point"));
        Assert.Contains(first, Names("w1/Skipestro/Worker/restore-point"));

        _swarm.Waiting = null;
        await Create().SaveAsync(yes: true, Ct);
        var second = Store.Read()!.Id;
        Assert.NotEqual(first, second);
        Assert.Equal([second], Names("data/Master/restore-point"));
        Assert.Equal([second], Names("w1/Skipestro/Worker/restore-point"));
        Assert.Equal([second, "point.json"], Names("person/restore-point").OrderBy(n => n == "point.json"));

        await Create().RemoveAsync(yes: true, Ct);
        Assert.False(Directory.Exists(At("data/Master/restore-point")));
        Assert.False(Directory.Exists(At("w1/Skipestro/Worker/restore-point")));
        Assert.False(Directory.Exists(At("person/restore-point")));
    }

    [Fact]
    public async Task Person_hears_what_is_lost_and_can_still_say_no()
    {
        var now = DateTimeOffset.UtcNow;
        _swarm.Tasks = [new("t1", "Same", "Done", now), new("t2", "Going on", "Review", now), new("t3", "Deleted later", "Done", now)];
        await Create().StartAsync(await Create().SaveAsync(yes: true, Ct));
        _swarm.Steps.Clear();
        _swarm.Tasks = [new("t1", "Same", "Done", now), new("t2", "Going on", "Done", now.AddHours(1)), new("t4", "New", "Done", now, "http://forge/issues/7")];
        _swarm.Repositories = ["app"];
        _swarm.Add("w9");
        var commands = Create(Store.CommandOf(Store.Read()!.Id));

        _terminal.Interactive = false;
        await Assert.ThrowsAsync<CliException>(() => commands.RollbackAsync(yes: false, [], Ct));

        Assert.Contains("  Lost: New (Done)", _terminal.Lines);
        Assert.Contains("  As it was: Going on (now Done)", _terminal.Lines);
        Assert.Contains("  Back again: Deleted later", _terminal.Lines);
        Assert.Contains("  http://forge/issues/7", _terminal.Lines);
        Assert.Contains(_terminal.Lines, l => l.Contains("catalog was changed", StringComparison.Ordinal));
        Assert.Contains(_terminal.Lines, l => l.Contains("'w9' was added since", StringComparison.Ordinal));
        Assert.DoesNotContain(_terminal.Lines, l => l.Contains("Same", StringComparison.Ordinal));
        Assert.Empty(_swarm.Steps);

        // An administrator says no: the workers run again, and nothing was begun.
        _swarm.Declines = true;
        await Assert.ThrowsAsync<NotElevatedException>(() => commands.RollbackAsync(yes: true, [], Ct));
        Assert.Equal(["stop w1", "stop w9", "start w1", "start w9"], _swarm.Steps);
        commands.CheckFinished();

        _swarm.Declines = false;
        await commands.RollbackAsync(yes: true, [], Ct);
        Assert.False(File.Exists(At("w9/Skipestro/Worker/data/worker.db")));
        Assert.Equal("start w1", _swarm.Steps[^1]);
    }

    [Fact]
    public async Task Command_of_the_restore_point_goes_back_also_from_a_master_that_does_not_answer()
    {
        await Create().SaveAsync(yes: true, Ct);
        Upgrade();
        _swarm.Exit = 5;

        Assert.Equal(5, await Create().RollbackAsync(yes: true, ["--app-home", "x"], Ct));
        var (program, arguments) = Assert.Single(_swarm.Here);
        Assert.StartsWith(Store.CommandOf(Store.Read()!.Id), program, StringComparison.Ordinal);
        Assert.Equal(["rollback", "--yes", "--app-home", "x"], arguments);
        Assert.Equal("tasks of 2.0.0", Read("data/Master/data/master.db"));

        _swarm.Answers = false;
        _swarm.Steps.Clear();
        await Create(Path.GetDirectoryName(program)!).RollbackAsync(yes: true, [], Ct);
        Assert.Equal("tasks of 1.0.0", Read("data/Master/data/master.db"));
        Assert.Equal(["close for good", "empty NATS", "script", "start w1"], _swarm.Steps);
        Assert.Equal("stop", Read("w1/Skipestro/Worker/told").Trim());
    }

    [Fact]
    public async Task Restore_point_needs_the_master_and_the_command_at_one_version()
    {
        Write("programs/Master/Skipestro.Master.exe", "0.9.0");
        Assert.Contains("0.9.0", await RefusedAsync(), StringComparison.Ordinal);
        File.Delete(At("programs/Master/Skipestro.Master.exe"));
        Assert.Contains("no master", await RefusedAsync(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<CliException>(() => Create().RollbackAsync(yes: true, [], Ct));
    }

    private RestorePointStore Store => new(At("person/restore-point"));

    private async Task<string> RefusedAsync()
    {
        var refused = await Assert.ThrowsAsync<CliException>(() => Create().SaveAsync(yes: true, Ct));
        Assert.Empty(_swarm.Steps);
        Assert.Null(Store.Read());
        return refused.Message;
    }

    private RestorePointCommands Create(string? folder = null) => new(
        _terminal,
        _swarm,
        new InstalledCommand(folder ?? At("Cli"), "1.0.0+abc"),
        Store,
        _swarm,
        _swarm,
        new MasterCommands(_terminal, _swarm, _swarm.Place, "1.0.0", "me"),
        new WorkerRestore(_swarm, _terminal),
        new DashboardInstaller(_terminal, _swarm, "herdr-app", At("herdr")),
        _ => Task.FromResult(_swarm.Answers ? "1.0.0" : null),
        TimeProvider.System,
        patience: TimeSpan.Zero);

    /// <summary>What an upgrade leaves behind.</summary>
    private void Upgrade()
    {
        _swarm.Steps.Clear();
        Write("Cli/skipestro.exe", "2.0.0");
        Write("Cli/new.txt", "x");
        Write("herdr/mods/projects/revision.txt", "newer");
        Write("programs/Master/Skipestro.Master.exe", "2.0.0");
        Write("data/Master/appsettings.json", Read("data/Master/appsettings.json").Replace("1.0.0", "2.0.0", StringComparison.Ordinal));
        Write("data/Master/data/master.db", "tasks of 2.0.0");
        File.Delete(At("data/Master/data/master.db-wal"));
        Write("w1/Skipestro/Worker/data/worker.db", "worker of 2.0.0");
        Write("w1/Skipestro/Worker/start.ps1", "start of 2.0.0");
        Directory.Move(At("w1/Skipestro/Worker/versions/1.0.0"), At("w1/Skipestro/Worker/versions/2.0.0"));
    }

    private string Undone(string points) => Assert.Single(Names(points), n => n.StartsWith("undone-", StringComparison.Ordinal));

    private string[] Names(string folder) => [.. Directory.GetFileSystemEntries(At(folder)).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private string At(string path) => Path.GetFullPath(Path.Combine(_root, path));

    private string Read(string path) => File.ReadAllText(At(path));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }

    /// <summary>The master, its service and NATS, the administrator, and the machines behind ssh. <see cref="Steps"/> has what was done.</summary>
    private sealed class Swarm(string root) : IMaster, ICatalogMaster, IPrograms, IElevation, IMasterService, IInstallScript, ISwarmMessages
    {
        private readonly List<string> _workers = [];
        private readonly HashSet<string> _running = [];
        private int _failAt;

        public MasterPlace Place { get; } = new(Path.Combine(root, "programs"), Path.Combine(root, "data")) { VersionOf = File.ReadAllText };

        public List<string> Steps { get; } = [];

        public Dictionary<string, string> State { get; } = [];

        public Dictionary<string, string> Version { get; } = [];

        public HashSet<string> Unreachable { get; } = [];

        public IReadOnlyList<TaskInfo> Tasks { get; set; } = [];

        public IReadOnlyList<string> Repositories { get; set; } = [];

        public List<(string Program, IReadOnlyList<string> Arguments)> Here { get; } = [];

        public string? Waiting { get; set; }

        public bool Answers { get; set; } = true;

        public bool Declines { get; set; }

        public int Exit { get; set; }

        /// <summary>Has the n-th call to a machine or an administrator from now on fail, after it did what it was to; none for 0.</summary>
        public void FailAt(int call) => _failAt = call;

        public void Add(string name)
        {
            _workers.Add(name);
            _running.Add(name);
            var folder = Path.Combine(root, name, "Skipestro", "Worker");
            Directory.CreateDirectory(Path.Combine(folder, "data"));
            Directory.CreateDirectory(Path.Combine(folder, "versions", "1.0.0"));
            var database = Path.Combine(folder, "data", "worker.db");
            File.WriteAllText(Path.Combine(folder, "appsettings.json"), JsonSerializer.Serialize(new { Worker = new { Id = name, DatabasePath = database } }));
            File.WriteAllText(database, "worker of 1.0.0");
            var control = """param($Command) Set-Content (Join-Path $PSScriptRoot 'told') $Command; '{"state":"Stopped"}'""";
            File.WriteAllText(Path.Combine(folder, "control.ps1"), control);
            File.WriteAllText(Path.Combine(folder, "versions", "1.0.0", "control.ps1"), control);
            File.WriteAllText(Path.Combine(folder, "versions", "1.0.0", "start.ps1"), "start of 1.0.0");
        }

        public Task<IReadOnlyList<TunnelInfo>> GetTunnelsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TunnelInfo>>(
            [.. _workers.Select(w => new TunnelInfo(w, $"agent@{w}", [], [], "Connected", DateTimeOffset.UtcNow, null, _running.Contains(w)))]);

        public Task<IReadOnlyList<WorkerInfo>> GetWorkersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<WorkerInfo>>(
            [.. _workers.Select(w => new WorkerInfo(w, true, State.GetValueOrDefault(w, "Idle"), Version.GetValueOrDefault(w, "1.0.0+abc"), []))]);

        public Task ControlWorkerAsync(string name, bool run, CancellationToken cancellationToken)
        {
            Steps.Add($"{(run ? "start" : "stop")} {name}");
            _ = run ? _running.Add(name) : _running.Remove(name);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TaskInfo>> GetTasksAsync(CancellationToken cancellationToken) => Task.FromResult(Tasks);

        public Task<CatalogInfo> GetCatalogAsync(CancellationToken cancellationToken) => Task.FromResult(new CatalogInfo(
            Repositories.ToDictionary(r => r, r => new RepositoryInfo(r, "main")), new Dictionary<string, WorkspaceInfo>(), new Dictionary<string, ForgeInfo>(), []));

        public Task<ProgramResult> RunWithInputAsync(
            string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken) => CallAsync(async () =>
        {
            var target = arguments[^2];
            if (Unreachable.Contains(target))
            {
                return new ProgramResult(255, "", "Connection timed out");
            }

            var bootstrap = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1].Split(' ')[^1]));
            var script = $"$env:LOCALAPPDATA = {RemoteScripts.Quote(Path.Combine(root, target.Split('@')[1]))}\n{bootstrap}";
            return await new SystemPrograms().RunWithInputAsync(
                "pwsh",
                ["-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
                input,
                onLine,
                cancellationToken);
        });

        // The administrator's side, as Program.cs runs it.
        public Task RunAsync(IReadOnlyList<string> arguments, Action<string> report, CancellationToken cancellationToken) => CallAsync(async () =>
        {
            if (Declines)
            {
                throw new NotElevatedException("no");
            }

            var restore = new MasterRestore(Place, this, this, (_, _) => this, report) { Patience = TimeSpan.Zero };
            switch (arguments[1])
            {
                case MasterCommands.SavePointCommand:
                    await restore.SaveAsync(arguments[3]);
                    break;
                case MasterCommands.RestorePointCommand:
                    await restore.RestoreAsync(arguments[3], arguments[5], arguments[7]);
                    break;
                default:
                    restore.Remove();
                    break;
            }

            return true;
        });

        public void Stop(bool keepDown = false) => Steps.Add(keepDown ? "close for good" : "close");

        public void Start() => Steps.Add("open");

        public Task<string?> WaitingAsync() => Task.FromResult(Waiting);

        public Task RemoveAsync()
        {
            Steps.Add("empty NATS");
            return Task.CompletedTask;
        }

        public Task RunAsync(string folder, IReadOnlyList<string> arguments, Action<string> report)
        {
            Steps.Add("script");
            Answers = true;
            File.Copy(Path.Combine(arguments[1], "Skipestro.Master.exe"), Place.Program, overwrite: true);
            return Task.CompletedTask;
        }

        public Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Here.Add((program, arguments));
            return Task.FromResult(Exit);
        }

        public Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) => throw new NotSupportedException(program);

        public Task<string> GetKeyAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SaveTunnelAsync(string name, string target, IReadOnlyList<string> hostKeys, IReadOnlyList<int> ports, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SetNatsKeyAsync(string name, string publicKey, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveTunnelAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetRepositoriesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetWorkspacesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<GitTokenInfo> TryGitTokenAsync(string repository, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProjectInfo>> GetProjectsAsync(string forge, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SaveForgeAsync(string name, string type, string url, string? token, string? appId, string? authorName, string? authorEmail, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SaveRepositoryAsync(string name, RepositoryInfo repository, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SaveWorkspaceAsync(string name, WorkspaceInfo workspace, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SaveProjectAsync(string name, ProjectEntry project, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveProjectAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveForgeAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveRepositoryAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemoveWorkspaceAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        private async Task<T> CallAsync<T>(Func<Task<T>> call)
        {
            var fails = _failAt > 0 && --_failAt == 0;
            var result = await call();
            return fails ? throw new CliException("cut short") : result;
        }
    }
}
