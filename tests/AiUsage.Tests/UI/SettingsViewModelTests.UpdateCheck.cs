using AiUsage.Models;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The update check switch: turning it off takes a known newer release off the notice at once,
/// from the window and from an edited settings.ini, so the next screen lock has nothing to install.</summary>
public partial class SettingsViewModelTests
{
    private const string KnownRelease = "https://example.invalid/release";

    [Fact]
    public void SwitchingTheUpdateCheckOffClearsTheKnownUpdateAtOnce()
    {
        var (vm, settings) = Build(new AppSettings { CheckForUpdates = true, KnownLatestTag = "v99.0.0", KnownLatestUrl = KnownRelease });
        Assert.True(vm.Main.Update.HasUpdate);

        vm.CheckForUpdates = false;

        Assert.False(settings.CheckForUpdates);
        Assert.False(vm.Main.Update.HasUpdate);

        vm.CheckForUpdates = true;

        Assert.True(vm.Main.Update.HasUpdate);
    }

    [Fact]
    public void AnEditedSettingsIniThatSwitchesTheUpdateCheckOffClearsTheKnownUpdate()
    {
        var (vm, settings) = Build(new AppSettings { CheckForUpdates = true, KnownLatestTag = "v99.0.0", KnownLatestUrl = KnownRelease });
        Assert.True(vm.Main.Update.HasUpdate);

        vm.ApplyFromIni(new AppSettings { CheckForUpdates = false, KnownLatestTag = "v99.0.0", KnownLatestUrl = KnownRelease });

        Assert.False(settings.CheckForUpdates);
        Assert.False(vm.Main.Update.HasUpdate);
    }
}
