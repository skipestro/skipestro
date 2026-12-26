using Spectre.Console;

namespace AgentSwarm.Cli;

/// <summary>Something to choose from a list.</summary>
internal sealed record Choice(string Name, string? Description = null, bool Selected = false);

/// <summary>A list in the terminal to tick any number of choices in.</summary>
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
            .UseConverter(c => string.IsNullOrWhiteSpace(c.Description)
                ? Markup.Escape(c.Name)
                : $"{Markup.Escape(c.Name.PadRight(width))}  [grey]{Markup.Escape(c.Description)}[/]");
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
}
