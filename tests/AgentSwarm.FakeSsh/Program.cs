// Stands in for ssh and ssh-keygen. What a connection does depends on the host: "up" stays connected, "drop" is lost
// right after it is up, any other cannot be reached. Every connection adds its arguments to <key's folder>/ssh.log.
if (args.Contains("-t"))
{
    var path = args[Array.IndexOf(args, "-f") + 1];
    File.WriteAllText(path, "private");
    File.WriteAllText(path + ".pub", "ssh-ed25519 AAAAfake agentswarm-master\n");
    return 0;
}

var key = args[Array.IndexOf(args, "-i") + 1];
File.AppendAllText(Path.Combine(Path.GetDirectoryName(key)!, "ssh.log"), $"{Environment.ProcessId} {string.Join(' ', args)}\n");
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
