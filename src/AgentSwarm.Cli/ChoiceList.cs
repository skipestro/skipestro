using Spectre.Console;

namespace AgentSwarm.Cli;

/// <summary>Something to choose from a list.</summary>
internal sealed record Choice(string Name, string? Description = null, bool Selected = false);

/// <summary>Lists in the terminal to choose from.</summary>
internal static class ChoiceList
{
    public static IReadOnlyList<string> Show(IAnsiConsole console, string question, IReadOnlyList<Choice> choices)
    {
        var width = choices.Max(c => c.Name.Length);
        var prompt = new MultiSelectionPrompt<Choice>()
            .Title(Markup.Escape(question))
            .InstructionsText("[grey](space to select, enter to accept)[/]")
            .NotRequired()
            .PageSize(15)
            .UseConverter(c => Line(c, width));
        foreach (var choice in choices)
        {
            var item = prompt.AddChoice(choice);
            if (choice.Selected)
            {
                item.Select();
            }
        }

        var chosen = console.Prompt(prompt).ToHashSet();
        return [.. choices.Where(chosen.Contains).Select(c => c.Name)];
    }

    /// <summary>A list to pick exactly one from, which typing narrows down.</summary>
    public static string ShowOne(IAnsiConsole console, string question, IReadOnlyList<Choice> choices)
    {
        var width = choices.Max(c => c.Name.Length);
        return console.Prompt(new SelectionPrompt<Choice>()
            .Title(Markup.Escape(question))
            .PageSize(15)
            .EnableSearch()
            .UseConverter(c => Line(c, width))
            .AddChoices(choices)).Name;
    }

    private static string Line(Choice choice, int width) =>
        string.IsNullOrWhiteSpace(choice.Description)
            ? Markup.Escape(choice.Name)
            : $"{Markup.Escape(choice.Name.PadRight(width))}  [grey]{Markup.Escape(choice.Description)}[/]";
}
