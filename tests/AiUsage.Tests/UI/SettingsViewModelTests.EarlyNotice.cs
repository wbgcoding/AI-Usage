using System.Text.RegularExpressions;
using AiUsage.Models;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The "early notice" rows of Settings > Notifications: they and their label exist only while an
/// account has a weekly window to warn about.</summary>
public partial class SettingsViewModelTests
{
    [Fact]
    public void TheEarlyNoticeChoicesExistOnlyWhileSomeAccountHasAWeeklyWindow()
    {
        var (vm, _) = Build();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(vm.HasUnusedEarlyChoices);

        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(WeeklySnapshot(), Now);

        Assert.True(vm.HasUnusedEarlyChoices);
        Assert.Contains(nameof(SettingsViewModel.HasUnusedEarlyChoices), changed);

        tile.Apply(
            new ProviderSnapshot("codex", [], null, SourceKind.LocalFile, Now, null, ProviderStatus.NoLocalData, null),
            Now, keepLastValues: false);

        Assert.False(vm.HasUnusedEarlyChoices);
    }

    [Fact]
    public void TheEarlyNoticeLabelAndItsRowsAreHiddenThroughTheSameFlag()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "SettingsWindow.xaml"));
        var label = xaml.IndexOf("Path=[Settings.UnusedEarly]}\" Style", StringComparison.Ordinal);
        Assert.True(label >= 0);
        var block = xaml[label..xaml.IndexOf("Settings.AttentionPerProvider", label, StringComparison.Ordinal)];

        Assert.Equal(2, Regex.Matches(block, "Visibility=\"\\{Binding HasUnusedEarlyChoices,").Count);
    }
}
