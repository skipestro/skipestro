using Spectre.Console;

namespace AgentSwarm.Cli;

/// <summary>What the person at the terminal sees and is asked.</summary>
internal interface ITerminal
{
    /// <summary>Whether someone is there to answer.</summary>
    bool Interactive { get; }

    void Write(string text);

    /// <summary>The answer to a question; empty when nobody is there or nothing was typed.</summary>
    string Ask(string question);

    /// <summary>As <see cref="Ask"/>, without showing what is typed.</summary>
    string AskSecret(string question);

    /// <summary>A yes or no, yes by default; no when nobody is there to say.</summary>
    bool Confirm(string question);

    /// <summary>The names chosen from a list, in its order; those selected beforehand when nobody is there to choose.</summary>
    IReadOnlyList<string> Choose(string question, IReadOnlyList<Choice> choices);

    /// <summary>The one name chosen from a list; somebody has to be there.</summary>
    string ChooseOne(string question, IReadOnlyList<Choice> choices);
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

    public string AskSecret(string question)
    {
        if (!Interactive)
        {
            return "";
        }

        Console.Write($"{question} ");
        var typed = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                typed.Length = Math.Max(0, typed.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return typed.ToString().Trim();
    }

    public bool Confirm(string question) =>
        Interactive && Ask($"{question} [Y/n]") is "" or "y" or "Y" or "yes";

    public IReadOnlyList<string> Choose(string question, IReadOnlyList<Choice> choices)
    {
        if (!Interactive || choices.Count == 0)
        {
            return [.. choices.Where(c => c.Selected).Select(c => c.Name)];
        }

        return ChoiceList.Show(Lists(), question, choices);
    }

    public string ChooseOne(string question, IReadOnlyList<Choice> choices) => ChoiceList.ShowOne(Lists(), question, choices);

    private static IAnsiConsole Lists() =>
        AnsiConsole.Profile.Capabilities is { Interactive: true, Ansi: true }
            ? AnsiConsole.Console
            : throw new CliException("This terminal cannot show a list to choose from: run the command in Windows Terminal.");
}

/// <summary>Something the person has to know or do before the command can go on; shown without a stack trace.</summary>
internal class CliException(string message) : Exception(message);
