using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.ViewModels;
using AiUsage.Views;
using AiUsage.Web;

namespace ReadmeShots;

/// <summary>The review pictures of the error texts and dialogs: tiles in the failed and the blocked
/// state, the sign-in window's blocked notice, the welcome window, the remove-account
/// confirmation and the statistics export dialog. Everything is drawn offscreen from a window that is never shown, in whatever theme
/// and language the review loop has set when it calls a render method.</summary>
internal static class ReviewDialogs
{

    private const string TileChromeXaml = """
        <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:controls="clr-namespace:AiUsage.Views.Controls;assembly=AI-Usage"
                Style="{StaticResource WindowChrome}" Padding="8"
                TextElement.Foreground="{DynamicResource Text.Primary}"
                RenderOptions.BitmapScalingMode="HighQuality">
            <controls:ProviderTile/>
        </Border>
        """;

    internal static void RenderFailedTile(SurfaceContext context, string id)
    {
        var now = DateTimeOffset.Now;
        RenderTile(
            new ProviderSnapshot("claude", [], null, SourceKind.None, now, null, ProviderStatus.Failed,
                new ProviderError("Status_Failed_Reason", "Action_Retry", "State.Failed.Detail.Http", "502",
                    Kind: ProviderError.KindForStatus(502), HttpStatus: 502)),
            now, context.Pick(ReviewSurfaces.WidgetWidth, ReviewSurfaces.MinWidgetWidth), context.OutputPath(id));
    }

    /// <summary>A provider that is read through its browser session only, before any sign-in.</summary>
    internal static void RenderNotSignedInTile(SurfaceContext context, string id, string providerId, string displayName)
    {
        var now = DateTimeOffset.Now;
        RenderTile(
            new ProviderSnapshot(providerId, [], null, SourceKind.None, now, null, ProviderStatus.NotSignedIn, null),
            now, context.Pick(ReviewSurfaces.WidgetWidth, ReviewSurfaces.MinWidgetWidth), context.OutputPath(id), displayName);
    }

    internal static void RenderBlockedTile(SurfaceContext context, string id)
    {
        var now = DateTimeOffset.Now;
        RenderTile(
            new ProviderSnapshot("claude", [], null, SourceKind.WebSession, now, null, ProviderStatus.Blocked, null),
            now, context.Pick(ReviewSurfaces.WidgetWidth, ReviewSurfaces.MinWidgetWidth), context.OutputPath(id));
    }

    internal static void RenderReadChangeTile(SurfaceContext context, string id)
    {
        var now = DateTimeOffset.Now;
        var windows = new[]
        {
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, now.AddHours(2), 300),
            new UsageWindow("Window_Weekly", WindowKind.Weekly, 18, now.AddDays(3), 10080),
        };
        RenderTile(
            new ProviderSnapshot("claude", windows, "Pro", SourceKind.WebSession, now, now, ProviderStatus.Ok, null, ReadChanged: true),
            now, context.Pick(ReviewSurfaces.WidgetWidth, ReviewSurfaces.MinWidgetWidth), context.OutputPath(id));
    }

    internal static void RenderCrash(string outputPath)
    {
        // A few lines of sample details: the box keeps its minimum height and grows with them.
        var details = string.Join(Environment.NewLine, Enumerable.Range(1, 6).Select(i =>
            $"   at Sample.Namespace.Type.Method{i}(String argument) in Sample.cs:line {i * 10}"));
        var window = new CrashWindow("System.InvalidOperationException: sample" + Environment.NewLine + details, @"C:\Sample\logs");
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    private static void RenderTile(ProviderSnapshot snapshot, DateTimeOffset now, double width, string outputPath,
        string displayName = "Claude")
    {
        var tile = new ProviderTileViewModel(snapshot.ProviderId, displayName) { SupportsInAppSignIn = true, Density = TileDensity.Full };
        tile.Apply(snapshot, now);

        var chrome = (Border)XamlReader.Parse(TileChromeXaml);
        chrome.DataContext = tile;

        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        chrome.Measure(new Size(width, double.PositiveInfinity));
        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        chrome.Measure(new Size(width, double.PositiveInfinity));
        Program.RenderToPng(chrome, width, Math.Ceiling(chrome.DesiredSize.Height), outputPath);
    }

    internal static void RenderBlockedSignIn(string outputPath)
    {
        var descriptor = new WebSessionDescriptor(
            "review", "https://example.test/", "https://example.test/login", ["example.test"], "review-sample");
        var window = new SignInWindow(descriptor);
        typeof(SignInWindow)
            .GetMethod("ShowBlockedNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, ["https://accounts.example.net/login"]);
        RenderWindowContent(window, window.Width, window.Height, outputPath);
    }

    internal static void RenderWelcome(DateTimeOffset now, string outputPath)
    {
        var tiles = new[]
            {
                ("claude", "Claude", ProviderStatus.Ok),
                ("codex", "Codex", ProviderStatus.NotSignedIn),
                ("cursor", "Cursor", ProviderStatus.NotSignedIn),
                ("gemini", "Gemini", ProviderStatus.NotSignedIn),
                ("copilot", "Copilot", ProviderStatus.NoLocalData),
            }
            .Select(entry =>
            {
                var tile = new ProviderTileViewModel(entry.Item1, entry.Item2) { SupportsInAppSignIn = entry.Item1 != "copilot" };
                tile.Apply(new ProviderSnapshot(entry.Item1, [], null, SourceKind.None, now, null, entry.Item3, null), now);
                return tile;
            })
            .ToList();
        var window = new WelcomeWindow(tiles, offerAutostart: true);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    /// <summary>The help window with one answer opened (the longest one), so both the collapsed rows and a wrapped answer show.</summary>
    internal static void RenderHelp(string outputPath)
    {
        var window = new HelpWindow("smartscreen");
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    internal static void RenderRemoveAccountConfirm(string outputPath)
    {
        var loc = LocalizationService.Instance;
        var window = new ConfirmWindow(
            loc["Settings.RemoveAccount"],
            loc["Settings.RemoveAccount.Confirm"],
            loc["Settings.RemoveAccount"],
            loc["Action.Cancel"],
            isDestructive: true,
            showExtraOption: true,
            extraOptionText: loc["Settings.RemoveAccount.AlsoHistory"]);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    /// <summary>The question the tile menu's Hide asks: hide only, or also stop reading.</summary>
    internal static void RenderHideProviderQuestion(string outputPath)
    {
        var loc = LocalizationService.Instance;
        var window = new ConfirmWindow(
            loc["Tile.Hide.Title"],
            loc["Tile.Hide.Message"],
            loc["Tile.Hide.Stop"],
            loc["Tile.Hide.Only"],
            showExtraOption: true,
            extraOptionText: loc["Tile.Hide.DontAsk"]);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    /// <summary>The restore question (with a long set-aside folder in it) and the notice shown after the restart.</summary>
    internal static void RenderRestoreConfirm(string outputPath)
    {
        var loc = LocalizationService.Instance;
        var preview = loc.Format("Settings.Backup.Preview",
            new DateTime(2026, 10, 10, 12, 0, 0).ToString("g", System.Globalization.CultureInfo.CurrentCulture),
            new DateTime(2026, 3, 2).ToString("d", System.Globalization.CultureInfo.CurrentCulture),
            new DateTime(2026, 9, 20).ToString("d", System.Globalization.CultureInfo.CurrentCulture), 3);
        var window = new ConfirmWindow(AppInfo.ProductName, preview + "\n\n" + loc.Format("Settings.Backup.RestoreConfirm", SampleSetAsideFolder),
            loc["Settings.Backup.RestoreButton"], loc["Action.Cancel"]);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    internal static void RenderRestoreNotice(string outputPath)
    {
        var loc = LocalizationService.Instance;
        var window = new ConfirmWindow(AppInfo.ProductName, loc.Format("Backup.Restored", SampleSetAsideFolder), loc["Action.Ok"], "");
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    /// <summary>The statistics export dialog with the given format and parts ticked; with no part
    /// ticked its export button shows disabled.</summary>
    internal static void RenderStatsExport(StatsExportChoice choice, string outputPath)
    {
        var window = new ExportDialog(choice);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    /// <summary>The trim dialog on its form (with sample pickers and a count), on a selection that holds
    /// nothing (delete disabled), or on the confirm step.</summary>
    internal static void RenderTrimDialog(bool noData, bool confirm, string outputPath)
    {
        var choices = new TrimChoices(
            ["claude", "codex", "gemini"], ["D:/Work/Atlas", "D:/Work/Beacon"], ["claude-opus-4-1", "gpt-5"], ["", "pc-laptop"],
            new DateOnly(2026, 1, 12), new DateOnly(2026, 10, 9));
        var model = new TrimDataModel(
            choices, _ => noData ? default : new TrimPreview(12_400_000, 5_100, 37, 214, 3_400_000),
            id => id.Length == 0 ? LocalizationService.Instance["Trim.Dialog.ThisPc"] : "Laptop");
        model.PreviewTask.GetAwaiter().GetResult();
        if (confirm)
            model.IsConfirming = true;
        var window = new TrimDataDialog(model);
        RenderWindowContent(window, window.Width, double.NaN, outputPath);
    }

    private const string SampleSetAsideFolder = @"D:/Data/AI-Usage/before-restore-20261010-084524";

    /// <summary>Draws a never-shown window's content at its own width; a NaN height means the content
    /// decides (the window sizes to its content). The window's own background is part of the picture,
    /// as it is on screen.</summary>
    private static void RenderWindowContent(Window window, double width, double height, string outputPath)
    {
        var root = WithWindowBackground(window, (FrameworkElement)window.Content);
        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.Measure(new Size(width, double.IsNaN(height) ? double.PositiveInfinity : height));
        Program.PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.Measure(new Size(width, double.IsNaN(height) ? double.PositiveInfinity : height));
        Program.RenderToPng(root, width, double.IsNaN(height) ? Math.Ceiling(root.DesiredSize.Height) : height, outputPath);
    }

    /// <summary>A window paints its own background behind its content; a content root that has none of
    /// its own (a plain panel) would show transparent in the picture. Such a root is put in a border
    /// carrying the window's background, which also fills the part of the window the content leaves
    /// free. A root that draws its own surface is returned as it is.</summary>
    private static FrameworkElement WithWindowBackground(Window window, FrameworkElement root)
    {
        var drawsBackground = root switch
        {
            Panel panel => panel.Background is not null,
            Border border => border.Background is not null,
            Control control => control.Background is not null,
            _ => false,
        };
        if (drawsBackground || window.Background is null)
            return root;

        window.Content = null;
        return new Border { Background = window.Background, Child = root };
    }
}
