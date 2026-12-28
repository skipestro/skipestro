// Stands in for ssh and ssh-keygen. What a connection does depends on the host: "up" stays connected, "drop" is lost
// right after it is up, any other cannot be reached. Every connection adds its arguments to <key's folder>/ssh.log.
// The user git at "denied" is not let in. A command (no -N) is written to commands.log there and answered with what answer.json there holds, if anything; while
// there is a file named hold it takes its time, and then notes in done.log that it was not cut short.
if (args.Contains("-t"))
{
    var path = args[Array.IndexOf(args, "-f") + 1];
    File.WriteAllText(path, "private");
    File.WriteAllText(path + ".pub", "ssh-ed25519 AAAAfake skipestro-master\n");
    return 0;
}

var key = args[Array.IndexOf(args, "-i") + 1];
if (!args.Contains("-N"))
{
    var folder = Path.GetDirectoryName(key)!;
    Append(Path.Combine(folder, "commands.log"), $"{args[^2]} {args[^1]}\n");
    if (args.Contains("git@denied"))
    {
        Console.Error.WriteLine("git@denied: Permission denied (publickey).");
        return 255;
    }

    if (args[^2] != "up")
    {
        Console.Error.WriteLine($"ssh: connect to host {args[^2]} port 22: Connection timed out");
        return 255;
    }

    if (File.Exists(Path.Combine(folder, "hold")))
    {
        while (File.Exists(Path.Combine(folder, "hold")))
        {
            Thread.Sleep(20);
        }

        File.WriteAllText(Path.Combine(folder, "done.log"), args[^1]);
    }

    var answer = Path.Combine(folder, "answer.json");
    if (!File.Exists(answer))
    {
        return 1;
    }

    Console.WriteLine(File.ReadAllText(answer));
    return 0;
}

Append(Path.Combine(Path.GetDirectoryName(key)!, "ssh.log"), $"{Environment.ProcessId} {string.Join(' ', args)}\n");
Console.Error.WriteLine("OpenSSH_for_Windows_8.1p1, LibreSSL 3.0.2");

var host = args[^1];
if (host is not ("up" or "drop"))
{
    Console.Error.WriteLine($"ssh: connect to host {host} port 22: Connection timed out");
    return 255;
}

for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "-R")
    {
        Console.Error.WriteLine($"debug1: remote forward success for: listen {args[i + 1]}");
    }
}

if (host == "drop")
{
    Console.Error.WriteLine("Timeout, server drop not responding.");
    return 255;
}

Thread.Sleep(Timeout.Infinite);
return 0;

// One process at a time: outside Windows two that append at once write over each other.
static void Append(string path, string line)
{
    while (true)
    {
        try
        {
            using var turn = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.AppendAllText(path, line);
            return;
        }
        catch (IOException ex) when (ex is not DirectoryNotFoundException)
        {
            Thread.Sleep(5);
        }
    }
}
