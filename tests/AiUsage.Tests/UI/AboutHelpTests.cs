using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The help and FAQ live in the About section of the real Settings window, built off screen.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class AboutHelpTests
{
    private sealed record HelpState(int Count, IReadOnlyList<string> Expanded, string Category);

    [Fact]
    public void The_about_page_lists_every_question_collapsed()
    {
        var state = OnWindow(window => new HelpState(window.HelpEntryCount, window.ExpandedHelpIds, ""));

        Assert.Equal(HelpContent.For(LocalizationService.Instance.ActiveCode).Count, state.Count);
        Assert.Empty(state.Expanded);
    }

    [Fact]
    public void Opening_the_help_for_an_entry_goes_to_about_and_expands_only_that_answer()
    {
        var state = OnWindow(window =>
        {
            window.ShowHelp(HelpContent.NoNumbers);
            window.ShowHelp(HelpContent.NotAnswering);
            return new HelpState(window.HelpEntryCount, window.ExpandedHelpIds, window.CurrentCategory);
        });

        Assert.Equal("About", state.Category);
        Assert.Equal([HelpContent.NotAnswering], state.Expanded);
    }

    [Fact]
    public void Opening_the_help_without_an_entry_keeps_the_open_answers()
    {
        var state = OnWindow(window =>
        {
            window.ShowHelp(HelpContent.NoNumbers);
            window.ShowHelp(null);
            return new HelpState(window.HelpEntryCount, window.ExpandedHelpIds, window.CurrentCategory);
        });

        Assert.Equal("About", state.Category);
        Assert.Equal([HelpContent.NoNumbers], state.Expanded);
    }

    [Fact]
    public void A_language_switch_rebuilds_the_list_and_keeps_the_open_answer()
    {
        var loc = LocalizationService.Instance;
        var state = OnWindow(window =>
        {
            window.ShowHelp(HelpContent.NoNumbers);
            loc.SetLanguage("en");
            return new HelpState(window.HelpEntryCount, window.ExpandedHelpIds, window.CurrentCategory);
        });

        Assert.Equal(HelpContent.English.Count, state.Count);
        Assert.Equal([HelpContent.NoNumbers], state.Expanded);
    }

    private static T OnWindow<T>(Func<SettingsWindow, T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                result = Build(work);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("settings window test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("settings window test failed", failure);
        return result!;
    }

    private static T Build<T>(Func<SettingsWindow, T> work)
    {
        using var appGate = TestApplication.BeginNew();
        var app = TestApplication.Create();
        app.InitializeComponent();
        var loc = LocalizationService.Instance;
        // The suite's ambient language is German; exactly that is put back afterwards.
        loc.SetLanguage("de");
        try
        {
            ThemeService.Apply(AppTheme.Nebula, Application.Current!.Resources.MergedDictionaries, LoadFromProductionAssembly, () => false);
            var settingsStore = new SettingsStore(TestPaths.CreateDirectory("about-help"));
            var settings = new AppSettings();
            var mainViewModel = new MainViewModel(settingsStore, settings);
            var settingsViewModel = new SettingsViewModel(mainViewModel, settings, settingsStore,
                isAutostartEnabled: () => false,
                enableAutostart: _ => true,
                disableAutostart: () => true,
                applyLanguage: _ => { },
                loadThemeDictionary: LoadFromProductionAssembly,
                fetchLatestRelease: _ => Task.FromResult<UpdateCheck.Release?>(null));
            return work(new SettingsWindow(settingsViewModel));
        }
        finally
        {
            loc.SetLanguage("de");
            Application.Current?.Shutdown();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }

    private static ResourceDictionary LoadFromProductionAssembly(Uri relativeUri) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relativeUri.OriginalString, UriKind.Absolute) };
}
