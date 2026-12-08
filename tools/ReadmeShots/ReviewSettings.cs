// The settings window for the review set: rendered offscreen (never shown), one picture per
// category of the view model's own list, in the theme, language and size the caller has applied.

using System.IO;
using System.Windows;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views;

namespace ReadmeShots;

internal static class ReviewSettings
{
    /// <summary>The page values of the settings sidebar, read from the view model so a new page
    /// shows up in the review set without a second list here.</summary>
    internal static IReadOnlyList<string> CategoryValues(string dataDirectory)
    {
        using var bundle = new Bundle(dataDirectory);
        return bundle.ViewModel.Categories.Select(choice => choice.Value).ToList();
    }

    internal static void RenderCategory(SurfaceContext context, string id, string category) =>
        Render(context, viewModel => viewModel.SelectedCategory = category, context.OutputPath(id));

    /// <summary>The Notifications page with "every day" switched off and Saturday and Sunday unchecked.</summary>
    internal static void RenderNotificationDays(SurfaceContext context, string id) =>
        Render(context, viewModel =>
        {
            viewModel.SelectedCategory = "Notifications";
            viewModel.AllDaysAllowed = false;
            foreach (var day in viewModel.QuietDays.Where(day => day.Day is DayOfWeek.Saturday or DayOfWeek.Sunday))
                day.IsAllowed = false;
        }, context.OutputPath(id));

    /// <summary>The Notifications page with two own thresholds: a window value for one agent and the
    /// "All windows" choice, which carries the agent's two notification switches.</summary>
    internal static void RenderOwnThresholds(SurfaceContext context, string id) =>
        Render(context, viewModel =>
        {
            viewModel.SelectedCategory = "Notifications";
            viewModel.AddThresholdOverrideCommand.Execute(null);
            var first = viewModel.OverrideRows[^1];
            first.SelectedAgent = viewModel.AgentChoices[0];
            first.SelectedWindow = first.Windows.Single(choice => choice.Value == OverrideWindow.Weekly);
            first.Percent = 60;
            viewModel.AddThresholdOverrideCommand.Execute(null);
            var second = viewModel.OverrideRows[^1];
            second.SelectedAgent = viewModel.AgentChoices[Math.Min(1, viewModel.AgentChoices.Count - 1)];
            second.SelectedWindow = second.Windows.Single(choice => choice.Value == OverrideWindow.AllWindows);
            second.NotifyOnResetEnabled = false;
        }, context.OutputPath(id));

    /// <summary>The Data page while a data folder move is running (button disabled, status text next
    /// to it).</summary>
    internal static void RenderMoving(SurfaceContext context, string id) =>
        Render(context, viewModel =>
        {
            viewModel.SelectedCategory = "Data";
            viewModel.IsMovingData = true;
        }, context.OutputPath(id));

    /// <summary>The Data page with stored deletions listed (one of them also blocking new data)
    /// and the undo button shown.</summary>
    internal static void RenderTrimList(SurfaceContext context, string id) =>
        Render(context, viewModel =>
        {
            viewModel.SelectedCategory = "Data";
            var created = new DateTimeOffset(2026, 9, 14, 9, 30, 0, TimeSpan.Zero);
            viewModel.ShowTrimRules(
            [
                new StoredTrimRule(2, created, new TrimRule("codex", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), "D:/Work/Atlas", Future: true), 12_400_000, "b.zip", true),
                new StoredTrimRule(1, created.AddDays(-30), new TrimRule("gemini"), 830_000, "a.zip", false),
            ], canUndo: true);
        }, context.OutputPath(id));

    /// <summary>The About page with the "Contacted today" list opened and three sample addresses in it.</summary>
    internal static void RenderContacts(SurfaceContext context, string id) =>
        Render(context, viewModel =>
        {
            viewModel.SelectedCategory = "About";
            var log = NetworkActivityLog.Shared;
            log.Record("api.github.com");
            log.Record("api.github.com", "copilot");
            log.Record("claude.ai", "claude");
            log.Record("claude.ai", "claude#2");
            log.Record("platform.claude.com", "claude~console");
            log.Record("chatgpt.com", "codex");
            log.Record("gemini.google.com", "gemini");
        }, context.OutputPath(id), window => window.AboutContactsExpander.IsExpanded = true);

    private static void Render(SurfaceContext context, Action<SettingsViewModel> prepare, string outputPath,
        Action<SettingsWindow>? afterWindow = null)
    {
        using var bundle = new Bundle(context.DataDirectory);
        var viewModel = bundle.ViewModel;
        var window = new SettingsWindow(viewModel);
        var root = (FrameworkElement)window.Content;
        var width = context.Pick(viewModel.SettingsWidth, window.MinWidth);

        // The page reads its stored deletions in the background; sample rows shown before that read
        // ends would be replaced by the empty list of the throwaway index.
        Program.PumpUntil(() => viewModel.TrimListLoadTask.IsCompleted, TimeSpan.FromSeconds(5), settle: TimeSpan.Zero);
        prepare(viewModel);
        afterWindow?.Invoke(window);
        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.Measure(new Size(width, double.PositiveInfinity));
        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Ceiling(root.DesiredSize.Height);
        Program.RenderToPng(root, width, height, outputPath);
    }

    /// <summary>A settings view model with sample providers behind it, and its disposal.</summary>
    private sealed class Bundle : IDisposable
    {
        private readonly MainViewModel _main;

        internal Bundle(string dataDirectory)
        {
            var now = DateTimeOffset.Now;
            var samples = SampleProviders.BuildReview(now);
            var settings = new AppSettings();
            var settingsStore = new SettingsStore(dataDirectory);
            var historyStore = new HistoryStore(dataDirectory, () => now);
            var providers = samples.Select(sample => (IUsageProvider)new SampleProviders.Provider(sample)).ToList();
            _main = new MainViewModel(settingsStore, settings, providers, historyStore);
            // The tiles start empty; with the sample answers the accounts that have a weekly window show
            // their rows (for example the early notice choices in Settings > Notifications).
            foreach (var tile in _main.Tiles)
                tile.Apply(samples.Single(sample => sample.Id == tile.ProviderId).Snapshot, now);

            // Fakes keep the run away from the real Run key and the process-wide language.
            ViewModel = new SettingsViewModel(_main, settings, settingsStore,
                isAutostartEnabled: () => false,
                enableAutostart: _ => true,
                disableAutostart: () => true,
                applyLanguage: _ => { },
                loadThemeDictionary: Program.LoadPack,
                historyStore: historyStore);
        }

        internal SettingsViewModel ViewModel { get; }

        public void Dispose()
        {
            ViewModel.Dispose();
            _main.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
