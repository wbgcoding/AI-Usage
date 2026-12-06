using AiUsage.Services;

namespace AiUsage.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>Raised when a tile's "Install update" link is clicked: the main window answers it by the
    /// same path as the update bar's button, so the confirm and restore dialogs stay identical.</summary>
    public event EventHandler? InstallUpdateRequested;

    /// <summary>A tile first reports a changed provider answer: the fix may already be released, so one
    /// forced update check runs in the background (rate limited inside <see
    /// cref="UpdateNoticeViewModel.CheckNowAsync"/>). The tiles follow the notice's version, so the
    /// result reaches them through <see cref="OnUpdateNoticeChanged"/>.</summary>
    private async void CheckForFixAfterReadChange()
    {
        try
        {
            await Update.CheckNowAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            (_logService ?? LogService.Shared).LogError($"Update check after a provider change failed ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>The update notice's version changed: every tile's read-change line names it (or goes back
    /// to "a fix is in progress").</summary>
    private void OnUpdateNoticeChanged(string? propertyName)
    {
        if (propertyName != nameof(UpdateNoticeViewModel.AvailableVersion))
            return;
        foreach (var tile in Tiles)
            tile.ReadChangeFixVersion = Update.AvailableVersion;
    }
}
