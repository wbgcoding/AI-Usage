using System.Text.Json;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The entry the settings window copies for the Claude Code status line.</summary>
[Trait("Layer", "Logic")]
public class StatusCommandTests
{
    [Fact]
    public void Status_line_entry_uses_forward_slashes_and_the_switch()
    {
        var entry = StatusCommand.StatusLineEntry(@"C:\Tools\AI-Usage.exe");

        Assert.Equal("\"statusLine\": { \"type\": \"command\", \"command\": \"C:/Tools/AI-Usage.exe --status\" }", entry);
    }

    [Fact]
    public void Status_line_entry_quotes_a_path_with_spaces()
    {
        var entry = StatusCommand.StatusLineEntry(@"C:\Program Files\AI-Usage\AI-Usage.exe");

        Assert.Contains("\"command\": \"\\\"C:/Program Files/AI-Usage/AI-Usage.exe\\\" --status\"", entry);
        var command = JsonDocument.Parse("{" + entry + "}").RootElement.GetProperty("statusLine").GetProperty("command").GetString();
        Assert.Equal("\"C:/Program Files/AI-Usage/AI-Usage.exe\" --status", command);
    }

    [Theory]
    [InlineData(@"C:\Tools\AI-Usage.exe")]
    [InlineData(@"D:\Mein Ordner\Ümlaut & Co\AI-Usage.exe")]
    public void Status_line_entry_is_valid_json_inside_braces(string exePath)
    {
        var entry = StatusCommand.StatusLineEntry(exePath);

        using var document = JsonDocument.Parse("{" + entry + "}");
        var statusLine = document.RootElement.GetProperty("statusLine");
        Assert.Equal("command", statusLine.GetProperty("type").GetString());
        Assert.EndsWith(" --status", statusLine.GetProperty("command").GetString());
    }
}
