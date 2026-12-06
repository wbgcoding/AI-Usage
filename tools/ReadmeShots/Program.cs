// README screenshots
//
// Renders the three pictures the README shows into .github/images/ from invented sample data:
//   home-claude-full.png   the widget with only the Claude tile, full density
//   home-overview.png      on the left the usage per day tile above the Claude and Codex tiles; on
//                          the right all five tiles in the small layout above the Claude tile in the
//                          light theme; each part with its caption drawn below it
//   token-usage.png        the whole statistics window on its 30 day range, every section filled,
//                          with its caption drawn below it
//
// Run it from the repository root:
//   dotnet run --project tools/ReadmeShots
//   dotnet run --project tools/ReadmeShots -- --images <folder>   the same pictures into another folder
//
// Everything is drawn offscreen (no window is ever shown), in English, with the dark theme, at twice
// the logical size, clipped to the app's own window corner radius with transparent corners. The
// widget uses a temporary data folder under .tmp/readme-shots-data that is removed again at the end,
// so nothing of the machine's real settings, history or usage index is read or written.
//
// Review mode draws every window, tile, dialog and menu the app has, for looking at them:
//   dotnet run --project tools/ReadmeShots -- --review <folder> [options]
//   --surfaces <list>   surface ids and/or @groups, comma separated (default: all). Groups: @widget,
//                       @stats, @settings, @tiles, @dialogs, @menus. An unknown value exits with 2
//                       and lists every valid id and group.
//   --lang <code>|all   a language code (en, de, es, fr, it, nl, pl, pt-BR, ro, tr, ja, zh-Hans) or all twelve (default: all)
//   --size min|default|both
//                       min = the window's smallest width, default = its normal width (default: both)
//   --theme <name>|all  Dark, Light, Nebula, Terminal or HighContrast (default: all)
// Files are named <surface-id>-<theme>-<language>-<size>.png. Nothing is written outside <folder>.
// <folder>/audit.txt lists, one line per finding (kind | surface | size | language | theme | element |
// detail), every single-line text that needs more width than it got (CLIPPED), every two visible
// siblings whose bounds intersect (OVERLAP) and every background, foreground or border that is not a
// theme colour (OFF-THEME); see LayoutAudit.cs, and AuditMark in the app for marking an element that
// is meant that way. The file is always written, empty when nothing is found.

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Stats.Pricing;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views;
using Microsoft.Data.Sqlite;

namespace ReadmeShots;

internal static class Program
{
    private const double WindowCornerRadius = 8;
    private const int ImageScale = 2;

    [STAThread]
    private static int Main(string[] args)
    {
        var reviewIndex = Array.IndexOf(args, "--review");
        string? reviewDirectory = null;
        ReviewOptions? reviewOptions = null;
        if (reviewIndex >= 0)
        {
            if (reviewIndex + 1 >= args.Length)
            {
                Console.Error.WriteLine("--review needs an output folder.");
                return 2;
            }
            if (reviewIndex != 0)
            {
                Console.Error.WriteLine("--review must be the first argument.");
                return 2;
            }
            reviewDirectory = Path.GetFullPath(args[reviewIndex + 1]);
            reviewOptions = ReviewOptions.Parse(args, reviewIndex + 2, out var parseError);
            if (reviewOptions is null)
            {
                Console.Error.WriteLine(parseError);
                return 2;
            }
        }
        string? imagesDirectory = null;
        if (reviewIndex < 0 && args.Length == 2 && args[0] == "--images")
            imagesDirectory = Path.GetFullPath(args[1]);
        else if (reviewIndex < 0 && args.Length > 0)
        {
            Console.Error.WriteLine($"Unknown argument \"{args[0]}\". Use --review <folder>, --images <folder> or no arguments.");
            return 2;
        }

        var repoRoot = FindRepoRoot();
        var outputDirectory = imagesDirectory ?? Path.Combine(repoRoot, ".github", "images");
        var dataDirectory = Path.Combine(repoRoot, ".tmp", "readme-shots-data");

        try
        {
            if (Directory.Exists(dataDirectory))
                Directory.Delete(dataDirectory, recursive: true);
            Directory.CreateDirectory(dataDirectory);
            if (reviewDirectory is null)
                Directory.CreateDirectory(outputDirectory);

            SetLanguage("en");

            // Every path the app itself would write to (settings, history, the project colour cache)
            // goes to the throwaway folder.
            AppPaths.SetOverride(dataDirectory);

            // Awaited work started by a view model continues on this thread while it pumps.
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LoadResources(application);

            if (reviewDirectory is not null && reviewOptions is not null)
            {
                var surfaces = ReviewSurfaces.Build(ReviewSettings.CategoryValues(dataDirectory));
                var themes = reviewOptions.ResolveThemes(out var optionError);
                var chosen = themes is null ? null : reviewOptions.Resolve(surfaces, out optionError);
                if (themes is null || chosen is null)
                {
                    Console.Error.WriteLine(optionError);
                    application.Shutdown();
                    return 2;
                }
                Directory.CreateDirectory(reviewDirectory);
                LayoutAudit.ReportPath = Path.Combine(reviewDirectory, "audit.txt");
                LayoutAudit.ThemeNames = ReviewSurfaces.Themes.Select(theme => theme.Name).ToArray();
                File.WriteAllText(LayoutAudit.ReportPath, "");
                RenderReviewSet(application, dataDirectory, reviewDirectory, reviewOptions, themes, chosen);
            }
            else
            {
                RenderHomeShots(dataDirectory, outputDirectory);
                RenderStatisticsShot(dataDirectory, outputDirectory);
            }

            application.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            // A pooled SQLite connection keeps stats.db open past its own dispose.
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dataDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void SetLanguage(string code)
    {
        var culture = LocalizationService.FormatCultureFor(code);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        LocalizationService.Instance.SetLanguage(code);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Run this from inside the repository.");
    }

    // The app's own App.xaml merges its resource files with bare relative paths, which only resolve
    // against the running exe's assembly. This tool is a different exe, so the same files are loaded
    // by their assembly qualified address instead, in the same order.
    private static void LoadResources(Application application)
    {
        var merged = application.Resources.MergedDictionaries;
        merged.Add(LoadPack(new Uri("Themes/Tokens.xaml", UriKind.Relative)));
        merged.Add(LoadPack(new Uri("Themes/Controls.xaml", UriKind.Relative)));
        merged.Add(LoadPack(new Uri("Themes/Icons.xaml", UriKind.Relative)));
        ThemeService.Apply(AppTheme.Dark, merged, LoadPack, () => false);
    }

    // The review set -----------------------------------------------------------------------------

    private static void RenderReviewSet(
        Application application, string dataDirectory, string reviewDirectory, ReviewOptions options,
        IReadOnlyList<(string Name, AppTheme Theme, bool HighContrast)> themes, IReadOnlyList<Surface> surfaces)
    {
        var now = DateTimeOffset.Now;
        var samples = SampleProviders.BuildReview(now);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var records = SampleUsage.Build(today);
        var busyDay = SampleUsage.PickBusyWeekday(records, today);
        var counter = new[] { 0 };

        foreach (var (name, theme, highContrast) in themes)
        {
            ThemeService.Apply(theme, application.Resources.MergedDictionaries, LoadPack, () => highContrast);
            foreach (var language in options.Languages)
            {
                SetLanguage(language);
                foreach (var surface in surfaces)
                {
                    // A surface without a smaller variant is drawn once, whatever --size says.
                    var sizes = surface.HasMinSize ? options.Sizes : [SizeKind.Default];
                    foreach (var size in sizes)
                    {
                        surface.Render(new SurfaceContext(
                            name, language, size, reviewDirectory, dataDirectory, samples, records, busyDay, now, counter));
                    }
                }
            }
        }
    }

    // The widget ---------------------------------------------------------------------------------

    private const string WidgetChromeXaml = """
        <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                xmlns:controls="clr-namespace:AiUsage.Views.Controls;assembly=AI-Usage"
                xmlns:vm="clr-namespace:AiUsage.ViewModels;assembly=AI-Usage"
                Style="{StaticResource WindowChrome}"
                TextElement.Foreground="{DynamicResource Text.Primary}"
                RenderOptions.BitmapScalingMode="HighQuality">
            <DockPanel LastChildFill="True">
                <controls:TitleBar DockPanel.Dock="Top" EyeSource="{Binding}" ShowWindowMenu="True" ShowStats="True"/>
                <ItemsControl ItemsSource="{Binding DisplayRows}" Margin="8,4,8,0" DockPanel.Dock="Top">
                    <ItemsControl.Resources>
                        <DataTemplate DataType="{x:Type vm:ProviderTileViewModel}">
                            <controls:ProviderTile Margin="0,0,0,4"/>
                        </DataTemplate>
                        <DataTemplate DataType="{x:Type vm:DayGridTileViewModel}">
                            <controls:DayGridTile Margin="0,0,0,4"/>
                        </DataTemplate>
                    </ItemsControl.Resources>
                    <ItemsControl.ItemContainerStyle>
                        <Style TargetType="ContentPresenter">
                            <Style.Triggers>
                                <DataTrigger Binding="{Binding IsHidden}" Value="True">
                                    <Setter Property="Visibility" Value="Collapsed"/>
                                </DataTrigger>
                            </Style.Triggers>
                        </Style>
                    </ItemsControl.ItemContainerStyle>
                </ItemsControl>
            </DockPanel>
        </Border>
        """;

    /// <summary>The widget's usage-per-day tile alone at a given width (the review mode's widget shots
    /// keep it hidden), so the week count that fits a wide widget can be looked at.</summary>
    internal static void RenderDayTile(string dataDirectory, IReadOnlyList<StatsRecord> records, double width, TileDensity density, string outputPath)
    {
        Directory.CreateDirectory(dataDirectory);
        var store = new StatsStore(dataDirectory);
        store.AddDelta(records);
        var tileViewModel = new DayGridTileViewModel(store) { Density = density };
        // Pump instead of blocking: the refresh resumes on this dispatcher after its background load.
        var refresh = tileViewModel.RefreshAsync();
        WaitForRefresh(refresh);

        var host = (Border)XamlReader.Parse("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:controls="clr-namespace:AiUsage.Views.Controls;assembly=AI-Usage"
                    Style="{StaticResource WindowChrome}" Padding="8"
                    TextElement.Foreground="{DynamicResource Text.Primary}">
                <controls:DayGridTile/>
            </Border>
            """);
        ((FrameworkElement)host.Child).DataContext = tileViewModel;
        for (var pass = 0; pass < 3; pass++)
        {
            PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
            host.Measure(new Size(width, double.PositiveInfinity));
            host.Arrange(new Rect(0, 0, width, host.DesiredSize.Height));
            host.UpdateLayout();
        }
        RenderToPng(host, width, Math.Ceiling(host.DesiredSize.Height), outputPath);
    }

    private static void RenderHomeShots(string dataDirectory, string outputDirectory)
    {
        var now = DateTimeOffset.Now;
        var samples = SampleProviders.Build(now);

        RenderWidget(dataDirectory, samples, now, visible: ["claude"], TileDensity.Full, Path.Combine(outputDirectory, "home-claude-full.png"));

        // The overview: its parts go to the throwaway folder, only the joined picture is kept.
        var parts = Path.Combine(dataDirectory, "overview-parts");
        Directory.CreateDirectory(parts);
        var twoAgents = SampleUsage.Build(DateOnly.FromDateTime(now.LocalDateTime))
            .Where(record => record.Provider is "claude" or "codex").ToList();
        var left = Path.Combine(parts, "two-agents.png");
        RenderWidget(Path.Combine(dataDirectory, "two-agents"), samples, now, visible: ["claude", "codex"], TileDensity.Full,
            left, dayRecords: twoAgents);
        var small = Path.Combine(parts, "all-small.png");
        RenderWidget(dataDirectory, samples, now, visible: AppSettings.KnownProviderIds, TileDensity.Mini, small);
        var light = Path.Combine(parts, "claude-light.png");
        ApplyTheme(AppTheme.Light);
        try
        {
            RenderWidget(dataDirectory, samples, now, visible: ["claude"], TileDensity.Full, light);
        }
        finally
        {
            ApplyTheme(AppTheme.Dark);
        }
        ComposeWithCaptions(
            [
                [(left, "Claude and Codex with usage per day")],
                [(small, "Every agent in the small layout"), (light, "The light theme")],
            ],
            Path.Combine(outputDirectory, "home-overview.png"));
    }

    private static void ApplyTheme(AppTheme theme)
    {
        ThemeService.Apply(theme, Application.Current.Resources.MergedDictionaries, LoadPack, () => false);
    }

    /// <summary>Places columns of finished pictures side by side on a transparent background, each
    /// column stacked top to bottom, with each picture's caption centred right below it. The README
    /// shows the result at <paramref name="shownWidth"/> pixels, so the caption is sized to read like
    /// small text there; its grey reads on GitHub's light and dark pages alike.</summary>
    private static void ComposeWithCaptions(
        IReadOnlyList<IReadOnlyList<(string Path, string Caption)>> columns, string outputPath, double shownWidth = 820)
    {
        const int gap = 48;
        static BitmapSource Read(string path)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            return image;
        }

        var images = columns.Select(column => column.Select(item => (Image: Read(item.Path), item.Caption)).ToList()).ToList();
        var columnWidths = images.Select(column => column.Max(item => item.Image.PixelWidth)).ToList();
        var width = columnWidths.Sum() + gap * (columns.Count - 1);
        var fontSize = Math.Round(13.5 * width / shownWidth);
        var captionGap = Math.Round(fontSize * 0.45);
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var brush = new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0x9E));
        brush.Freeze();
        FormattedText Caption(string caption) =>
            new(caption, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, brush, 1);
        double ItemHeight((BitmapSource Image, string Caption) item) =>
            item.Image.PixelHeight + captionGap + Math.Ceiling(Caption(item.Caption).Height);
        var height = (int)Math.Ceiling(images.Max(column => column.Sum(ItemHeight) + gap * (column.Count - 1)));

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            double x = 0;
            for (var c = 0; c < images.Count; c++)
            {
                double y = 0;
                foreach (var item in images[c])
                {
                    var left = x + (columnWidths[c] - item.Image.PixelWidth) / 2.0;
                    context.DrawImage(item.Image, new Rect(left, y, item.Image.PixelWidth, item.Image.PixelHeight));
                    var caption = Caption(item.Caption);
                    context.DrawText(caption, new Point(Math.Round(left + (item.Image.PixelWidth - caption.Width) / 2), y + item.Image.PixelHeight + captionGap));
                    y += ItemHeight(item) + gap;
                }
                x += columnWidths[c] + gap;
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
        Console.WriteLine($"{Path.GetFileName(outputPath)}: {bitmap.PixelWidth} x {bitmap.PixelHeight}");
    }

    internal static void RenderWidget(
        string dataDirectory, IReadOnlyList<SampleProviders.Sample> samples, DateTimeOffset now,
        IReadOnlyList<string> visible, TileDensity density, string outputPath, double width = 380, double zoom = 1,
        Action<ProviderTileViewModel>? history = null, string? barColorMode = null,
        IReadOnlyList<StatsRecord>? dayRecords = null)
    {
        var settings = new AppSettings();
        foreach (var id in AppSettings.KnownProviderIds)
            settings.Providers[id].Visible = visible.Contains(id);

        // The usage per day tile reads a token index of its own, filled with the given records; the
        // cost estimate stays off so no price list is ever downloaded for a picture.
        StatsStore? statsStore = null;
        if (dayRecords is not null)
        {
            Directory.CreateDirectory(dataDirectory);
            statsStore = new StatsStore(dataDirectory);
            statsStore.AddDelta(dayRecords);
            settings.ShowCostEstimate = false;
            // The usage per day tile on top, the agents below it in their usual order.
            settings.Providers[AppSettings.DayGridTileId] = new ProviderSettings { Visible = true, Order = 0 };
            for (var i = 0; i < AppSettings.KnownProviderIds.Count; i++)
                settings.Providers[AppSettings.KnownProviderIds[i]].Order = i + 1;
        }

        var settingsStore = new SettingsStore(dataDirectory);
        var historyStore = new HistoryStore(dataDirectory, () => now);
        var providers = samples.Select(sample => (IUsageProvider)new SampleProviders.Provider(sample)).ToList();
        var viewModel = new MainViewModel(settingsStore, settings, providers, historyStore, statsStore: statsStore);

        try
        {
            foreach (var tile in viewModel.Tiles)
            {
                var sample = samples.Single(candidate => candidate.Id == tile.ProviderId);
                tile.Density = density;
                tile.Apply(sample.Snapshot, now);
                // Stands in for the answers of the local token index, which a picture never reads.
                long[] sampleTokens = tile.RealProviderId == "codex" ? [742_118, 14_386_520] : [1_823_457, 41_217_903, 6_104_220];
                var index = 0;
                foreach (var key in tile.WindowTokenKeys)
                    tile.SetWindowTokens(key, sampleTokens[index++ % sampleTokens.Length]);
                if (barColorMode is not null)
                {
                    // Stands in for the per model and agent rows of the index, in the same way.
                    tile.BarColorMode = barColorMode;
                    var shareRows = SampleShareRows(tile.RealProviderId);
                    foreach (var key in tile.WindowTokenKeys)
                        tile.SetWindowShares(key, shareRows);
                }
                if (history is not null)
                    history(tile);
                else if (sample.History is { } points)
                    tile.UpdateHistory(points, [], now - TimeSpan.FromDays(7), now);
            }

            if (statsStore is not null)
            {
                viewModel.DayGridTile.Density = density;
                // Pump instead of blocking: the refresh resumes on this dispatcher after its background load.
                var refresh = viewModel.DayGridTile.RefreshAsync();
                WaitForRefresh(refresh);
            }

            var chrome = (Border)XamlReader.Parse(WidgetChromeXaml);
            chrome.DataContext = viewModel;
            // The widget's own zoom: the chrome is drawn at this factor inside the same window width.
            if (zoom != 1)
                chrome.LayoutTransform = new ScaleTransform(zoom, zoom);

            // Bindings activate at data-bind priority, so the dispatcher gets a turn before and after each
            // layout pass: the first fills the list, the second binds the tiles the list just created.
            PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
            chrome.Measure(new Size(width, double.PositiveInfinity));
            PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
            chrome.Measure(new Size(width, double.PositiveInfinity));
            var height = Math.Ceiling(chrome.DesiredSize.Height);
            RenderToPng(chrome, width, height, outputPath);
        }
        finally
        {
            viewModel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static IReadOnlyList<WindowShareRow> SampleShareRows(string providerId) => providerId switch
    {
        "claude" => [new("claude-opus-4-8", false, 520_000), new("claude-opus-4-8", true, 140_000), new("claude-sonnet-5", false, 180_000), new("claude-haiku-4-5", true, 90_000)],
        _ => [new("gpt-5.6-sol", false, 700_000), new("gpt-5.6-terra", false, 240_000), new("gpt-5.6-luna", false, 60_000)],
    };

    // The statistics window ------------------------------------------------------------------------

    private static void RenderStatisticsShot(string dataDirectory, string outputDirectory)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var records = ReviewSurfaces.WithSubagents(SampleUsage.Build(today));
        var folder = Path.Combine(dataDirectory, "token-usage");
        var window = Path.Combine(dataDirectory, "token-usage-window.png");
        // Every section filled: quota history for the limits and the plan forecast, plans for its
        // prices, invented sessions for the session list.
        RenderStatistics(folder, records, SampleUsage.PickBusyWeekday(records, today), fullHeight: true,
            window,
            seed: store =>
            {
                SampleLimits.Seed(folder, DateTimeOffset.Now, records);
                ReviewSurfaces.SeedSessions(store, records);
            },
            configure: viewModel =>
            {
                viewModel.PlanOf = key => key == "claude" ? "Max" : key == "codex" ? "Plus" : null;
                viewModel.Recompute();
            });
        ComposeWithCaptions([[(window, "The token usage window, every section")]], Path.Combine(outputDirectory, "token-usage.png"));
    }

    /// <summary>A cost service on a fixed, seeded price list and exchange rates that never touches the network, so
    /// the shots always show the cost figures.</summary>
    private static CostService BuildFixedCostService(string dataDirectory)
    {
        var cacheDirectory = Path.Combine(dataDirectory, "price-cache");
        Directory.CreateDirectory(cacheDirectory);
        var stamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        // USD per token: input, output, cache read, cache creation.
        (string Model, double In, double Out, double Read, double Create)[] prices =
        [
            ("claude-opus-4-8", 15e-6, 75e-6, 1.5e-6, 18.75e-6),
            ("claude-opus-4-6", 15e-6, 75e-6, 1.5e-6, 18.75e-6),
            ("claude-opus-4-5", 5e-6, 25e-6, 0.5e-6, 6.25e-6),
            ("claude-sonnet-5", 3e-6, 15e-6, 0.3e-6, 3.75e-6),
            ("claude-sonnet-4-6", 3e-6, 15e-6, 0.3e-6, 3.75e-6),
            ("claude-sonnet-4-5", 3e-6, 15e-6, 0.3e-6, 3.75e-6),
            ("claude-haiku-4-5", 1e-6, 5e-6, 0.1e-6, 1.25e-6),
            ("gpt-5.6-sol", 1.25e-6, 10e-6, 0.125e-6, 0),
            ("gpt-5.6-terra", 0.75e-6, 6e-6, 0.075e-6, 0),
            ("gpt-5.6-luna", 0.25e-6, 2e-6, 0.025e-6, 0),
            ("gpt-5-codex", 1.25e-6, 10e-6, 0.125e-6, 0),
            ("gemini-3-pro", 2e-6, 12e-6, 0.2e-6, 0),
            ("gemini-3-flash", 0.5e-6, 3e-6, 0.05e-6, 0),
        ];
        static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        var models = string.Join(",", prices.Select(p =>
            $"\"{p.Model}\":{{\"input\":{N(p.In)},\"output\":{N(p.Out)},\"cacheRead\":{N(p.Read)}"
            + (p.Create > 0 ? $",\"cacheCreation\":{N(p.Create)}" : "") + "}"));
        File.WriteAllText(Path.Combine(cacheDirectory, "model-prices.json"), $"{{\"fetchedAt\":\"{stamp}\",\"models\":{{{models}}}}}");
        // Rates per euro: about 0.92 euro per dollar.
        File.WriteAllText(Path.Combine(cacheDirectory, "ecb-rates.json"), $"{{\"rates\":{{\"USD\":{N(1 / 0.92)}}},\"fetchedAt\":\"{stamp}\"}}");
        return new CostService(() => true, () => CostCurrency.Usd, cacheDirectory, networkAllowed: () => false);
    }

    /// <summary>The statistics window on its 30 day range with the busy day selected, never shown.</summary>
    internal static StatsWindow BuildStatisticsWindow(
        string dataDirectory, IReadOnlyList<StatsRecord> records, DateOnly busyDay,
        Action<StatsStore>? seed = null, Action<StatsViewModel>? configure = null)
    {
        Directory.CreateDirectory(dataDirectory);
        var store = new StatsStore(dataDirectory);
        store.AddDelta(records);
        seed?.Invoke(store);

        var viewModel = new StatsViewModel(store, cost: BuildFixedCostService(dataDirectory));
        viewModel.Recompute();
        viewModel.SelectedRangeChoice = viewModel.RangeChoices.Single(choice => choice.Value == "Month");
        if (!PumpUntil(() => !viewModel.IsLoading, TimeSpan.FromSeconds(10), settle: TimeSpan.FromSeconds(1)))
            Console.Error.WriteLine("Warning: the stats view model was still loading after 10 seconds; the picture may be incomplete.");
        configure?.Invoke(viewModel);

        var window = new StatsWindow(viewModel);
        viewModel.SelectDay(busyDay);
        // The project colours and icons resolve on a background task and land back on this thread.
        PumpUntil(() => false, TimeSpan.FromSeconds(2), settle: TimeSpan.Zero);
        return window;
    }

    internal static void RenderStatistics(
        string dataDirectory, IReadOnlyList<StatsRecord> records, DateOnly busyDay, bool fullHeight, string outputPath,
        bool minWidth = false, Action<StatsStore>? seed = null, Action<StatsViewModel>? configure = null,
        Func<StatsWindow, FrameworkElement>? region = null)
    {
        var window = BuildStatisticsWindow(dataDirectory, records, busyDay, seed, configure);
        var viewModel = (StatsViewModel)window.DataContext;

        // Cut just above the provider section, and
        // without the scrollbar a cut-off page would otherwise show.
        var width = minWidth ? window.MinWidth : 900;
        var root = (FrameworkElement)window.Content;
        window.ContentScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        root.Measure(new Size(width, 2400));
        root.Arrange(new Rect(0, 0, width, 2400));
        root.UpdateLayout();
        // Offscreen the scroller raises no SizeChanged, so the grid learns its width here and the
        // second pass draws it reaching back as far as the card is wide.
        viewModel.MonthGridAvailableWidth = window.MonthGridScroller.ActualWidth;
        PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.Measure(new Size(width, 2400));
        root.Arrange(new Rect(0, 0, width, 2400));
        root.UpdateLayout();
        if (fullHeight)
        {
            root.Measure(new Size(width, double.PositiveInfinity));
            root.UpdateLayout();
        }
        if (region is not null)
        {
            RenderRegion(root, region(window), width, Math.Ceiling(root.DesiredSize.Height), outputPath);
            return;
        }

        var height = fullHeight
            ? Math.Ceiling(root.DesiredSize.Height)
            : Math.Floor(window.ProviderSection.TranslatePoint(new Point(0, 0), root).Y - 4);
        RenderToPng(root, width, height, outputPath);
    }

    /// <summary>One element of a laid out window as its own picture, with a little air around it.</summary>
    private static void RenderRegion(FrameworkElement root, FrameworkElement element, double width, double height, string outputPath)
    {
        const double air = 12;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.UpdateLayout();
        LayoutAudit.Check(element, outputPath);

        var origin = element.TranslatePoint(new Point(0, 0), root);
        var area = Rect.Intersect(
            new Rect(origin.X - air, origin.Y - air, element.ActualWidth + 2 * air, element.ActualHeight + 2 * air),
            new Rect(0, 0, width, height));
        var full = new RenderTargetBitmap(
            (int)Math.Ceiling(width * ImageScale), (int)Math.Ceiling(height * ImageScale),
            96 * ImageScale, 96 * ImageScale, PixelFormats.Pbgra32);
        full.Render(root);

        var crop = new CroppedBitmap(full, new Int32Rect(
            (int)Math.Floor(area.X * ImageScale), (int)Math.Floor(area.Y * ImageScale),
            Math.Min(full.PixelWidth - (int)Math.Floor(area.X * ImageScale), (int)Math.Ceiling(area.Width * ImageScale)),
            Math.Min(full.PixelHeight - (int)Math.Floor(area.Y * ImageScale), (int)Math.Ceiling(area.Height * ImageScale))));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(crop));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
        Console.WriteLine($"{Path.GetFileName(outputPath)}: {crop.PixelWidth} x {crop.PixelHeight}");
    }

    // Shared -------------------------------------------------------------------------------------------

    internal static void RenderToPng(FrameworkElement root, double width, double height, string outputPath)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        PumpUntil(() => false, TimeSpan.FromMilliseconds(300), settle: TimeSpan.Zero);
        root.UpdateLayout();
        LayoutAudit.Check(root, outputPath);
        root.Clip = new RectangleGeometry(new Rect(0, 0, width, height), WindowCornerRadius, WindowCornerRadius);

        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * ImageScale), (int)Math.Ceiling(height * ImageScale),
            96 * ImageScale, 96 * ImageScale, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
        Console.WriteLine($"{Path.GetFileName(outputPath)}: {bitmap.PixelWidth} x {bitmap.PixelHeight}");
    }

    /// <summary>Pumps the dispatcher until <paramref name="done"/> holds or the timeout passes, then for
    /// <paramref name="settle"/> more. Returns whether the condition was met in time.</summary>
    internal static bool PumpUntil(Func<bool> done, TimeSpan timeout, TimeSpan settle)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !done())
            PumpOnce();
        var met = done();

        var settleUntil = DateTime.UtcNow + settle;
        while (DateTime.UtcNow < settleUntil)
            PumpOnce();
        return met;
    }

    /// <summary>Waits for a refresh task on the dispatcher and fails clearly when it never finishes.</summary>
    internal static void WaitForRefresh(Task refresh)
    {
        if (!PumpUntil(() => refresh.IsCompleted, TimeSpan.FromSeconds(30), settle: TimeSpan.Zero))
            throw new TimeoutException("The refresh did not finish within 30 seconds.");
        refresh.GetAwaiter().GetResult();
    }

    /// <summary>One resource file of the app, loaded by its assembly qualified address.</summary>
    internal static ResourceDictionary LoadPack(Uri relative) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relative.OriginalString, UriKind.Absolute) };

    private static void PumpOnce()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        Thread.Sleep(10);
    }
}
