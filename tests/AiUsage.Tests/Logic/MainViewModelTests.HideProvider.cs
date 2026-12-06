using AiUsage.Models;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The tile menu's Hide entry: ask once whether the provider also stops being read, or act on the
/// remembered answer. The eye popup's un/hide is never asked.</summary>
public partial class MainViewModelTests
{
    private static MainViewModel.HideAnswer HideOnlyAnswer => new(StopReading: false, Remember: false);

    [Theory]
    [InlineData(false, false, false, HideProviderActions.Ask)]
    [InlineData(true, false, true, HideProviderActions.Ask)]
    [InlineData(false, true, false, HideProviderActions.HideOnly)]
    [InlineData(true, true, true, HideProviderActions.HideAndStop)]
    public void WhileTheSettingIsAskTheTileMenuAsksAndActsOnTheAnswer(bool stopReading, bool remember, bool readingOff, string storedAfter)
    {
        var settings = new AppSettings();
        var (vm, _, _) = Build(settings);
        var asked = 0;
        vm.AskHideProvider = () => { asked++; return new MainViewModel.HideAnswer(stopReading, remember); };
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        tile.HideCommand.Execute(null);

        Assert.Equal(1, asked);
        Assert.True(tile.IsHidden);
        Assert.Equal(readingOff, tile.ReadingOff);
        Assert.Equal(readingOff, settings.Providers["claude"].ReadingOff);
        Assert.Equal(storedAfter, vm.HideProviderAction);
        Assert.Equal(storedAfter, settings.HideProviderAction);
    }

    [Theory]
    [InlineData(HideProviderActions.HideOnly, false)]
    [InlineData(HideProviderActions.HideAndStop, true)]
    public void ARememberedAnswerActsAtOnceWithoutTheQuestion(string stored, bool readingOff)
    {
        var (vm, _, _) = Build(new AppSettings { HideProviderAction = stored });
        var asked = 0;
        vm.AskHideProvider = () => { asked++; return HideOnlyAnswer; };
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        tile.HideCommand.Execute(null);

        Assert.Equal(0, asked);
        Assert.True(tile.IsHidden);
        Assert.Equal(readingOff, tile.ReadingOff);
        Assert.False(vm.Tiles.Single(t => t.ProviderId == "codex").ReadingOff);
    }

    [Fact]
    public void WithoutADialogTheTileMenuOnlyHidesTheTile()
    {
        var (vm, _, _) = Build(new AppSettings());
        var tile = vm.Tiles.Single(t => t.ProviderId == "gemini");

        tile.HideCommand.Execute(null);

        Assert.True(tile.IsHidden);
        Assert.False(tile.ReadingOff);
    }

    [Fact]
    public void TheEyePopupHidesAndShowsWithoutTheQuestionWhateverTheSetting()
    {
        var (vm, _, _) = Build(new AppSettings { HideProviderAction = HideProviderActions.HideAndStop });
        var asked = 0;
        vm.AskHideProvider = () => { asked++; return HideOnlyAnswer; };
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        vm.ToggleHiddenCommand.Execute("claude");
        Assert.True(tile.IsHidden);
        vm.ToggleHiddenCommand.Execute("claude");
        Assert.False(tile.IsHidden);

        Assert.Equal(0, asked);
        Assert.False(tile.ReadingOff);
    }

    [Fact]
    public void AnUnknownStoredActionBehavesLikeAsk()
    {
        var (vm, _, _) = Build(new AppSettings { HideProviderAction = "Sometimes" });

        Assert.Equal(HideProviderActions.Ask, vm.HideProviderAction);
    }
}
