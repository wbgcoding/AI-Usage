using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Views;
using AiUsage.Views.Controls;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The help text lives in code (German and English only) and the window shows it off screen.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class HelpContentTests
{
    [Fact]
    public void Both_languages_carry_the_same_entries_in_the_same_order()
    {
        Assert.NotEmpty(HelpContent.English);
        Assert.Equal(HelpContent.English.Select(e => e.Id), HelpContent.German.Select(e => e.Id));
        Assert.Equal(HelpContent.English.Count, HelpContent.English.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void Every_text_is_filled_and_free_of_en_and_em_dashes()
    {
        foreach (var entry in HelpContent.English.Concat(HelpContent.German))
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Id));
            Assert.False(string.IsNullOrWhiteSpace(entry.Question), entry.Id);
            Assert.False(string.IsNullOrWhiteSpace(entry.Answer), entry.Id);
            foreach (var text in new[] { entry.Question, entry.Answer })
            {
                Assert.DoesNotContain((char)0x2013, text);
                Assert.DoesNotContain((char)0x2014, text);
            }
        }
    }

    [Fact]
    public void German_is_used_for_de_and_English_for_every_other_language()
    {
        Assert.Same(HelpContent.German, HelpContent.For("de"));
        Assert.Same(HelpContent.English, HelpContent.For("en"));
        Assert.Same(HelpContent.English, HelpContent.For("ja"));
        Assert.Same(HelpContent.English, HelpContent.For("xx"));
        Assert.Same(HelpContent.English, HelpContent.For(""));
    }

    [Fact]
    public void The_entry_ids_the_tile_menu_opens_exist()
    {
        var ids = HelpContent.English.Select(e => e.Id).ToList();

        Assert.Contains(HelpContent.NoNumbers, ids);
        Assert.Contains(HelpContent.NotAnswering, ids);
    }

    [Theory]
    [InlineData(ProviderStatus.Failed, "not-answering")]
    [InlineData(ProviderStatus.Blocked, "not-answering")]
    [InlineData(ProviderStatus.SourceUnavailable, "not-answering")]
    [InlineData(ProviderStatus.NotSignedIn, "no-numbers")]
    [InlineData(ProviderStatus.NoLocalData, "no-numbers")]
    public void The_tile_menu_opens_the_entry_that_matches_the_status(ProviderStatus status, string expected) =>
        Assert.Equal(expected, ProviderTile.HelpEntryFor(status));

    [Fact]
    public void The_window_lists_every_entry_collapsed_unless_one_is_asked_for()
    {
        var (count, closed, opened) = RunOnSta(() =>
        {
            var plain = new HelpWindow();
            var named = new HelpWindow(HelpContent.NotAnswering);
            return (plain.EntryCount, plain.ExpandedIds.ToList(), named.ExpandedIds.ToList());
        });

        Assert.Equal(HelpContent.For(LocalizationService.Instance.ActiveCode).Count, count);
        Assert.Empty(closed);
        Assert.Equal([HelpContent.NotAnswering], opened);
    }

    private static T RunOnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            using var appGate = TestApplication.BeginNew();
            var app = TestApplication.Create();
            app.InitializeComponent();
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Application.Current?.Shutdown();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
            }
        })
        { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("help window test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("help window test failed", failure);
        return result!;
    }
}
