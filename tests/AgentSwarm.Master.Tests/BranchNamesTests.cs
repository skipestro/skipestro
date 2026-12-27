using AgentSwarm.Master.Catalog;
using AgentSwarm.Master.Tasks;

namespace AgentSwarm.Master.Tests;

/// <summary>Task branch names from templates, and the names git takes.</summary>
public sealed class BranchNamesTests
{
    private const string TaskId = "0123456789abcdef0123456789abcdef";

    private static BranchFacts Facts(string title, long? issue = null) => new(TaskId, title, issue, "app");

    [Fact]
    public void Template_is_filled_from_the_task()
    {
        var name = BranchNames.FromTemplate("agent/{issue}-{slug}", Facts("Fix the NATS reconnect, again!", 42));

        Assert.Equal("agent/42-fix-the-nats-reconnect-again", name.Name);
        Assert.Equal(
            "app/01234567/0123456789abcdef0123456789abcdef",
            BranchNames.FromTemplate("{repo}/{shortId}/{taskId}", Facts("Anything")).Name);
    }

    [Fact]
    public void Template_with_a_placeholder_the_task_lacks_gives_no_name()
    {
        var name = BranchNames.FromTemplate("agent/{issue}-{slug}", Facts("Fix it"));

        Assert.Null(name.Name);
        Assert.Equal(BranchNameProblem.MissingPlaceholder, name.Problem);
        Assert.Contains("{issue}", name.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Title_mostly_not_in_Latin_letters_gives_no_name_but_shows_what_it_would_be()
    {
        var name = BranchNames.FromTemplate("agent/{issue}-{slug}", Facts("Добавить повтор подключения к NATS", 7));

        Assert.Null(name.Name);
        Assert.Equal(BranchNameProblem.TitleNotLatin, name.Problem);
        Assert.Equal("agent/7-nats", name.Rejected);
        Assert.Equal(BranchNameProblem.TitleNotLatin, BranchNames.FromTemplate("{slug}", Facts("Исправить ошибку")).Problem);
    }

    [Fact]
    public void Title_partly_not_in_Latin_letters_keeps_its_Latin_words()
    {
        Assert.Equal("fix-nats-reconnect", BranchNames.FromTemplate("{slug}", Facts("Fix NATS reconnect (переподключение)")).Name);
    }

    [Fact]
    public void Title_without_letters_or_digits_gives_no_slug()
    {
        var name = BranchNames.FromTemplate("agent/{slug}", Facts("?!"));

        Assert.Equal(BranchNameProblem.EmptySlug, name.Problem);
        Assert.Null(name.Rejected);
    }

    [Fact]
    public void Long_title_is_cut_at_a_word_boundary()
    {
        var (slug, _) = BranchNames.Slug("Make the scheduler prefer workers that already hold a clone of the repository");

        Assert.Equal("make-the-scheduler-prefer-workers-that", slug);
        Assert.True(slug.Length <= BranchNames.MaxSlugLength);
        Assert.Equal(new string('a', BranchNames.MaxSlugLength), BranchNames.Slug(new string('a', 60)).Slug);
    }

    [Fact]
    public void Name_longer_than_the_limit_is_refused_with_the_name()
    {
        var template = "team/" + new string('x', 90) + "/{slug}";

        var name = BranchNames.FromTemplate(template, Facts("Fix the bug"));

        Assert.Equal(BranchNameProblem.TooLong, name.Problem);
        Assert.Equal("team/" + new string('x', 90) + "/fix-the-bug", name.Rejected);
    }

    [Theory]
    [InlineData("feature/x y")]
    [InlineData("feature//x")]
    [InlineData("/feature")]
    [InlineData("feature/")]
    [InlineData("feature/.x")]
    [InlineData("feature/x.lock")]
    [InlineData("feature..x")]
    [InlineData("feature/x.")]
    [InlineData("-feature")]
    [InlineData("feature@{1}")]
    [InlineData("feature~1")]
    [InlineData("feature:x")]
    [InlineData("feature\\x")]
    [InlineData("@")]
    [InlineData("")]
    public void Name_git_refuses_is_invalid(string branch)
    {
        var name = BranchNames.Check(branch);

        Assert.Null(name.Name);
        Assert.Equal(BranchNameProblem.Invalid, name.Problem);
    }

    [Theory]
    [InlineData("Fix it", 42L, "agent/42-fix-it-01234567")]
    [InlineData("Fix it", null, "agent/fix-it-01234567")]
    [InlineData("Добавить повтор подключения к NATS", 42L, "agent/42-01234567")]
    [InlineData("?!", null, "agent/01234567")]
    public void Fallback_has_the_parts_the_task_gives(string title, long? issue, string branch) =>
        Assert.Equal(branch, BranchNames.Fallback(Facts(title, issue)));

    [Theory]
    [InlineData("feature/APP-12_retry")]
    [InlineData("agent/42-fix")]
    [InlineData("fix/ошибка")]
    public void Name_git_takes_is_valid(string branch) => Assert.Equal(branch, BranchNames.Check(branch).Name);

    [Fact]
    public void Template_with_an_unknown_placeholder_is_refused_by_the_catalog()
    {
        var options = new MasterOptions { BranchTemplate = "agent/{ticket}-{slug}" };
        options.Repositories["app"] = new CatalogRepository { Url = "ssh://forge/app.git", BranchTemplate = "{owner}/{slug}" };

        Assert.Contains(new MasterOptionsValidator().Validate(null, options).Failures!, f => f.Contains("'{ticket}' is not a placeholder", StringComparison.Ordinal));
        Assert.Contains(CatalogRules.Errors(CatalogContent.Of(options), []), f => f.Contains("Repository 'app'", StringComparison.Ordinal) && f.Contains("{owner}", StringComparison.Ordinal));
    }
}
