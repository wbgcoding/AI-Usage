using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The status line builder: the choices travel as switches on the copied command and the
/// <c>--status</c> run reads them back.</summary>
[Trait("Layer", "Logic")]
public class StatusLineOptionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Json = """
        {
          "version": 1,
          "updated": "2026-12-11T12:00:00Z",
          "providers": [
            { "id": "claude", "name": "Claude", "account": "Work", "status": "ok", "windows": [
              { "kind": "fiveHour", "label": "5h", "usedPercent": 42, "resetsAt": "2026-12-11T14:14:00Z" },
              { "kind": "weekly", "label": "week", "usedPercent": 63, "resetsAt": "2026-12-14T16:00:00Z" },
              { "kind": "other", "label": "Opus", "usedPercent": 10 } ] },
            { "id": "codex", "name": "Codex", "account": null, "status": "ok", "windows": [
              { "kind": "fiveHour", "label": "5h", "usedPercent": 5 } ] }
          ]
        }
        """;

    [Fact]
    public void Default_options_add_no_switch()
    {
        Assert.Equal("", StatusLineOptions.Default.ToArguments());
        var entry = StatusCommand.StatusLineEntry(@"C:\Tools\AI-Usage.exe", StatusLineOptions.Default);
        Assert.Contains("C:/Tools/AI-Usage.exe --status\"", entry);
    }

    [Fact]
    public void Switches_round_trip_through_the_command_line()
    {
        var options = new StatusLineOptions { Providers = ["claude"], Hidden = ["reset", "account"], OneLine = true };

        var args = options.ToArguments();
        var parsed = StatusLineOptions.Parse(["--status", .. args.Split(' ')]);

        Assert.Equal("--providers claude --hide reset,account --one-line", args);
        Assert.Equal(["claude"], parsed.Providers);
        Assert.Equal(["reset", "account"], parsed.Hidden);
        Assert.True(parsed.OneLine);
    }

    [Fact]
    public void Parse_ignores_unknown_parts()
    {
        var parsed = StatusLineOptions.Parse(["--status", "--hide", "nonsense,week"]);

        Assert.Equal(["week"], parsed.Hidden);
    }

    [Fact]
    public void FormatLines_follows_the_options()
    {
        var all = StatusCommand.FormatLines(Json, Now)!;
        Assert.Equal(2, all.Count);
        Assert.Equal("Claude (Work) 42% 5h (2h 14m) · 63% week (3d 4h) · 10% Opus", all[0]);

        var trimmed = StatusCommand.FormatLines(Json, Now, new StatusLineOptions
        {
            Providers = ["claude"],
            Hidden = [StatusLineOptions.ResetTime, StatusLineOptions.Account, StatusLineOptions.OtherWindows],
        })!;
        Assert.Equal(["Claude 42% 5h · 63% week"], trimmed);

        var oneLine = StatusCommand.FormatLines(Json, Now, new StatusLineOptions { Hidden = [StatusLineOptions.ResetTime], OneLine = true })!;
        Assert.Equal(["Claude (Work) 42% 5h · 63% week · 10% Opus | Codex 5% 5h"], oneLine);
    }

    [Fact]
    public void Hiding_every_window_leaves_the_name_instead_of_no_data()
    {
        var lines = StatusCommand.FormatLines(Json, Now, new StatusLineOptions
        {
            Hidden = [StatusLineOptions.FiveHour, StatusLineOptions.Weekly, StatusLineOptions.OtherWindows],
        })!;

        Assert.Equal(["Claude (Work)", "Codex"], lines);
    }

    [Fact]
    public void Settings_with_every_provider_ticked_name_none()
    {
        var settings = new AppSettings { StatusLineProviders = [.. AppSettings.KnownProviderIds], StatusLineHidden = ["account", "bogus"] };

        var options = SettingsViewModel.BuildStatusLineOptions(settings);

        Assert.Empty(options.Providers);
        Assert.Equal(["account"], options.Hidden);
    }

    [Fact]
    public void Preview_shows_the_real_status_with_the_chosen_options()
    {
        var options = new StatusLineOptions { Providers = ["codex"], Hidden = [] };
        Assert.Equal("Codex 5% 5h", SettingsViewModel.BuildStatusLinePreview(Json, Now, options));
    }

    [Fact]
    public void Preview_falls_back_to_a_sample_without_a_status_file()
    {
        var preview = SettingsViewModel.BuildStatusLinePreview(null, Now, StatusLineOptions.Default);
        Assert.StartsWith(ProviderRegistry.Kinds[0].DisplayName + " 42% 5h (2h 14m) · 63% week (3d 4h)", preview);
        Assert.Equal(ProviderRegistry.Kinds.Count, preview.Split(Environment.NewLine).Length);

        var oneLine = SettingsViewModel.BuildStatusLinePreview(null, Now, new StatusLineOptions { OneLine = true, Hidden = [StatusLineOptions.ResetTime] });
        Assert.DoesNotContain(Environment.NewLine, oneLine);
        Assert.DoesNotContain("(", oneLine);
    }

    [Fact]
    public void Preview_falls_back_to_the_sample_when_the_status_has_no_chosen_provider()
    {
        var options = new StatusLineOptions { Providers = ["gemini"] };
        Assert.StartsWith("Gemini ", SettingsViewModel.BuildStatusLinePreview(Json, Now, options));
    }
}
