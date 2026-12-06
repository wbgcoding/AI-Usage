using AiUsage.Models;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class HideProviderActionsTests
{
    [Theory]
    [InlineData("Ask", "Ask")]
    [InlineData("hideonly", "HideOnly")]
    [InlineData("HIDEANDSTOP", "HideAndStop")]
    [InlineData("Sometimes", "Ask")]
    [InlineData("", "Ask")]
    [InlineData(null, "Ask")]
    public void NormalizeKeepsTheThreeActionsAndFallsBackToAsk(string? stored, string expected) =>
        Assert.Equal(expected, HideProviderActions.Normalize(stored));

    [Theory]
    [InlineData("Ask", "ask")]
    [InlineData("HideOnly", "hide")]
    [InlineData("HideAndStop", "stop")]
    [InlineData("junk", "ask")]
    public void TheSettingsFileUsesThreeShortWords(string action, string word) =>
        Assert.Equal(word, HideProviderActions.ToIni(action));

    [Theory]
    [InlineData("ask", "Ask")]
    [InlineData(" Hide ", "HideOnly")]
    [InlineData("STOP", "HideAndStop")]
    [InlineData("maybe", null)]
    public void TheSettingsFileWordsReadBackAndUnknownOnesAreRefused(string word, string? expected) =>
        Assert.Equal(expected, HideProviderActions.FromIni(word));
}
