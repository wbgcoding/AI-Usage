using AiUsage.Models;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A tile's "settings for this account" entry reaches the main window with the account key.</summary>
public partial class MainViewModelTests
{
    [Fact]
    public void ATileSettingsRequestIsForwardedWithItsAccountKey()
    {
        var (vm, _, _) = Build(new AppSettings());
        var keys = new List<string>();
        vm.ProviderSettingsRequested += (_, key) => keys.Add(key);

        vm.Tiles.Single(t => t.ProviderId == "claude").OpenSettingsCommand.Execute(null);

        Assert.Equal(["claude"], keys);
    }
}
