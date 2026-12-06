using System.Xml.Linq;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The tile menu's entries that depend on the provider: the token usage of this provider
/// (only where the statistics read local token counts) and its status page (always, when it has one).</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TileMenuTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData("claude", "Claude", true)]
    [InlineData("codex", "Codex", true)]
    [InlineData("gemini", "Gemini", true)]
    [InlineData("cursor", "Cursor", false)]
    [InlineData("copilot", "Copilot", false)]
    public void The_menu_offers_the_token_usage_only_where_tokens_are_counted_and_the_status_page_always(
        string providerId, string displayName, bool tokenEntry)
    {
        var viewModel = new ProviderTileViewModel(providerId, displayName);

        Assert.Equal(tokenEntry, viewModel.ShowTokenStatsMenuItem);
        Assert.Equal(LocalizationService.Instance.Format("Tile.Menu.TokenStats", displayName), viewModel.TokenStatsMenuHeader);
        Assert.True(viewModel.ShowStatusPageMenuItem);
    }

    [Fact]
    public void The_menu_entries_bind_to_the_per_provider_values()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "ProviderTile.xaml"));
        XElement Item(string name) => document.Descendants(Presentation + "MenuItem")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == name);

        var tokens = Item("TokenStatsMenuItem");
        Assert.Equal("{Binding TokenStatsMenuHeader}", (string?)tokens.Attribute("Header"));
        Assert.Equal("{Binding ShowTokenStatsCommand}", (string?)tokens.Attribute("Command"));
        Assert.StartsWith("{Binding ShowTokenStatsMenuItem,", (string?)tokens.Attribute("Visibility"), StringComparison.Ordinal);

        var status = Item("StatusPageMenuItem");
        Assert.Contains("Tile.Menu.StatusPage", (string?)status.Attribute("Header"), StringComparison.Ordinal);
        Assert.Equal("{Binding OpenStatusPageCommand}", (string?)status.Attribute("Command"));
        Assert.StartsWith("{Binding ShowStatusPageMenuItem,", (string?)status.Attribute("Visibility"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_account_settings_entry_sits_above_hide_and_raises_the_settings_request()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "ProviderTile.xaml"));
        var items = document.Descendants(Presentation + "MenuItem").ToList();
        var entry = items.Single(e => (string?)e.Attribute(Xaml + "Name") == "AccountSettingsMenuItem");
        Assert.Equal("{Binding OpenSettingsCommand}", (string?)entry.Attribute("Command"));
        Assert.Contains("Tile.Settings", (string?)entry.Attribute("Header"), StringComparison.Ordinal);
        var hide = items.Single(e => ((string?)e.Attribute("Command")) == "{Binding HideCommand}");
        Assert.True(items.IndexOf(entry) < items.IndexOf(hide));

        var tile = new ProviderTileViewModel("claude#2", "Claude", "claude");
        var raised = 0;
        tile.SettingsRequested += (_, _) => raised++;

        tile.OpenSettingsCommand.Execute(null);

        Assert.Equal(1, raised);
    }

    [Fact]
    public void The_token_entry_of_a_second_account_asks_for_its_provider()
    {
        var tile = new ProviderTileViewModel("claude#2", "Claude", "claude");
        var raised = 0;
        tile.TokenStatsRequested += (_, _) => raised++;

        tile.ShowTokenStatsCommand.Execute(null);

        Assert.Equal(1, raised);
        Assert.True(tile.ShowTokenStatsMenuItem);
    }
}
