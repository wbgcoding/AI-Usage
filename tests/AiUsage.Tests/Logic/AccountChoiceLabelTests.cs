using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public sealed class AccountChoiceLabelTests
{
    private static readonly string Mail = "user" + "@" + "example.com";

    [Fact]
    public void The_known_identity_comes_first()
    {
        Assert.Equal(TextCompose.Pair("Claude", Mail), AccountChoiceLabel.Compose("Claude", "claude#2", Mail, "Work"));
    }

    [Fact]
    public void The_own_name_stands_in_while_no_identity_is_known()
    {
        Assert.Equal(TextCompose.Pair("Claude", "Work"), AccountChoiceLabel.Compose("Claude", "claude#2", "  ", "Work"));
    }

    [Fact]
    public void An_extra_account_without_identity_or_name_shows_its_number()
    {
        Assert.Equal(TextCompose.WithDetail("Claude", "3"), AccountChoiceLabel.Compose("Claude", "claude#3", null, null));
    }

    [Fact]
    public void The_first_account_without_identity_shows_the_bare_name()
    {
        Assert.Equal("Claude", AccountChoiceLabel.Compose("Claude", "claude", null, " "));
    }

    [Fact]
    public void A_signed_out_account_keeps_a_label()
    {
        Assert.Equal("Codex", AccountChoiceLabel.Compose("Codex", "codex#", null, null));
    }
}
