namespace AgentSwarm.Cli;

/// <summary>What the person at the terminal sees and is asked.</summary>
internal interface ITerminal
{
    /// <summary>Whether someone is there to answer.</summary>
    bool Interactive { get; }

    void Write(string text);

    /// <summary>The answer to a question; empty when nobody is there or nothing was typed.</summary>
    string Ask(string question);

    /// <summary>A yes or no, yes by default; no when nobody is there to say.</summary>
    bool Confirm(string question);
}

internal sealed class SystemTerminal : ITerminal
{
    public bool Interactive => !Console.IsInputRedirected;

    public void Write(string text) => Console.WriteLine(text);

    public string Ask(string question)
    {
        if (!Interactive)
        {
            return "";
        }

        Console.Write($"{question} ");
        return Console.ReadLine()?.Trim() ?? "";
    }

    public bool Confirm(string question) =>
        Interactive && Ask($"{question} [Y/n]") is "" or "y" or "Y" or "yes";
}

/// <summary>Something the person has to know or do before the command can go on; shown without a stack trace.</summary>
internal sealed class CliException(string message) : Exception(message);
