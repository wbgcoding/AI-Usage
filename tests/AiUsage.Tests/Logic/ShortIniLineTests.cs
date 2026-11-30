using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class ShortIniLineTests
{
    [Fact]
    public void A_short_line_stays_as_it_is()
    {
        Assert.Equal("unknown_key=1", MainWindow.ShortIniLine("unknown_key=1"));
    }

    [Fact]
    public void A_long_line_is_cut_to_57_characters_plus_dots()
    {
        var result = MainWindow.ShortIniLine(new string('a', 70));

        Assert.Equal(new string('a', 57) + "...", result);
    }

    // The cut at 57 characters fell between the two halves of an emoji: the lone high surrogate
    // made the toast XML unparsable and disabled toasts for the rest of the session.
    [Fact]
    public void The_cut_never_splits_a_surrogate_pair()
    {
        var line = new string('a', 56) + "\U0001F600" + new string('b', 20);

        var result = MainWindow.ShortIniLine(line);

        Assert.Equal(new string('a', 56) + "...", result);
        Assert.Equal(result, new System.Text.UTF8Encoding(false, true).GetString(new System.Text.UTF8Encoding(false, true).GetBytes(result)));
    }
}
