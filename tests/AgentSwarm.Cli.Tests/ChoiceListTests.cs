using Spectre.Console.Testing;

namespace AgentSwarm.Cli.Tests;

public sealed class ChoiceListTests
{
    [Fact]
    public void Ticked_choices_are_returned_in_the_order_of_the_list()
    {
        using var console = new TestConsole().Interactive().EmitAnsiSequences();

        // From the bottom up: the third is ticked, the second, ticked beforehand, is not any more, and the first is ticked.
        foreach (var key in (ConsoleKey[])[ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Spacebar, ConsoleKey.UpArrow, ConsoleKey.Spacebar,
            ConsoleKey.UpArrow, ConsoleKey.Spacebar, ConsoleKey.Enter])
        {
            console.Input.PushKey(key);
        }

        // Brackets are markup unless escaped.
        var chosen = ChoiceList.Show(console, "Which [ones]?", [new Choice("a", "The [first]"), new Choice("bb", Selected: true), new Choice("c")]);

        Assert.Equal(["a", "c"], chosen);
        Assert.Contains("The [first]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void One_is_picked()
    {
        using var console = new TestConsole().Interactive().EmitAnsiSequences();
        console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);

        Assert.Equal("b", ChoiceList.ShowOne(console, "Which [one]?", [new Choice("a", "The [first]"), new Choice("b")]));
    }

    [Fact]
    public void Nothing_can_be_chosen()
    {
        using var console = new TestConsole().Interactive().EmitAnsiSequences();
        console.Input.PushKey(ConsoleKey.Enter);

        Assert.Empty(ChoiceList.Show(console, "Which?", [new Choice("a")]));
    }
}
