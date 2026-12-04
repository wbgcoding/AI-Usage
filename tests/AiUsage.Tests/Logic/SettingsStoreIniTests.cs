using System.Text;
using AiUsage.Models;
using AiUsage.Storage;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class SettingsStoreIniTests : IDisposable
{
    private readonly List<DisposableTestDirectory> _tempDirectories = [];

    private string TempDirectory()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-settings-ini");
        _tempDirectories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
            directory.Dispose();
    }

    private static string IniPath(string directory) => Path.Combine(directory, SettingsIni.FileName);

    private static string JsonPath(string directory) => Path.Combine(directory, AppPaths.SettingsFileName);

    private static void WriteEdit(string directory, Func<string, string> edit, DateTime? stamp = null)
    {
        var path = IniPath(directory);
        File.WriteAllText(path, edit(File.ReadAllText(path)));
        File.SetLastWriteTimeUtc(path, stamp ?? DateTime.UtcNow.AddSeconds(5));
    }

    [Fact]
    public void A_save_writes_the_ini_beside_the_json()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = new AppSettings { Theme = "Light" };

        store.SaveNow(settings);

        Assert.Equal(SettingsIni.Write(settings), File.ReadAllText(IniPath(directory)));
    }

    [Fact]
    public void A_save_with_a_locked_ini_keeps_the_new_json_settings_on_reload()
    {
        var directory = TempDirectory();
        using (var store = new SettingsStore(directory))
        {
            var settings = new AppSettings { Theme = "Light" };
            Assert.True(store.SaveNow(settings));
            settings.Theme = "Dark";
            using (File.Open(IniPath(directory), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.True(store.SaveNow(settings));
        }

        using var reloadStore = new SettingsStore(directory);
        Assert.Equal("Dark", reloadStore.Load().Theme);
    }

    [Fact]
    public void Load_preserves_the_folder_path_in_an_ini_in_the_system_code_page()
    {
        var directory = TempDirectory();
        const string folder = @"D:\Größe";
        // The loader reads a non-UTF-8 ini with the OS ANSI code page, so the file is written with it too.
        var ansi = CodePagesEncodingProvider.Instance.GetEncoding(0)
            ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        // A system code page that cannot hold the folder name (for example Japanese) has nothing to preserve here.
        if (ansi.GetString(ansi.GetBytes(folder)) != folder)
            return;

        File.WriteAllBytes(IniPath(directory), ansi.GetBytes($"[stats]\r\nshared_folder = {folder}\r\n"));

        using var store = new SettingsStore(directory);
        Assert.Equal(folder, store.Load().SharedFolder);
    }

    [Fact]
    public void Load_lays_an_edited_ini_over_the_json_and_keeps_the_lines_it_cannot_use()
    {
        var directory = TempDirectory();
        using (var store = new SettingsStore(directory))
            store.SaveNow(new AppSettings());
        WriteEdit(directory, text => text.Replace("theme = System", "theme = Dark").Replace("zoom = 100", "zoom = big"));

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("Dark", loaded.Theme);
        Assert.Equal(100, loaded.ZoomPercent);
        Assert.Equal("zoom = big", Assert.Single(reloadStore.LastIniErrors).Text);
    }

    [Fact]
    public void An_ini_the_app_wrote_itself_never_overrides_the_json()
    {
        var directory = TempDirectory();
        using (var store = new SettingsStore(directory))
            store.SaveNow(new AppSettings());
        // A hand edit of the json (or a change the load makes itself) after the ini was written.
        var json = JsonPath(directory);
        File.WriteAllText(json, File.ReadAllText(json).Replace("\"theme\": \"System\"", "\"theme\": \"Light\""));
        File.SetLastWriteTimeUtc(IniPath(directory), DateTime.UtcNow.AddMinutes(5));

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();
        reloadStore.EnsureIniFile(loaded);

        Assert.Equal("Light", loaded.Theme);
        Assert.Contains("theme = System", File.ReadAllText(IniPath(directory)));
    }

    [Fact]
    public void A_json_with_a_null_ini_hash_loads_and_counts_like_one_without_a_hash()
    {
        var directory = TempDirectory();
        using (var store = new SettingsStore(directory))
            store.SaveNow(new AppSettings());
        WriteEdit(directory, text => text.Replace("theme = System", "theme = Dark"));
        var json = JsonPath(directory);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(json))!.AsObject();
        node["iniHash"] = null;
        File.WriteAllText(json, node.ToJsonString());
        File.SetLastWriteTimeUtc(IniPath(directory), DateTime.UtcNow.AddMinutes(5));

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("Dark", loaded.Theme);
    }

    [Fact]
    public void A_json_from_a_version_without_the_ini_wins_when_it_is_newer()
    {
        var directory = TempDirectory();
        using (var store = new SettingsStore(directory))
            store.SaveNow(new AppSettings());
        WriteEdit(directory, text => text.Replace("theme = System", "theme = Dark"), DateTime.UtcNow.AddMinutes(-5));
        var json = JsonPath(directory);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(json))!.AsObject();
        node.Remove("iniHash");
        File.WriteAllText(json, node.ToJsonString());

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();
        reloadStore.EnsureIniFile(loaded);

        Assert.Equal("System", loaded.Theme);
        Assert.Empty(reloadStore.LastIniErrors);
        Assert.Equal(SettingsIni.Write(loaded), File.ReadAllText(IniPath(directory)));
    }

    [Fact]
    public void A_missing_ini_is_created_on_demand()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = store.Load();

        store.EnsureIniFile(settings);

        Assert.Equal(SettingsIni.Write(settings), File.ReadAllText(IniPath(directory)));
    }

    [Fact]
    public void A_save_never_overwrites_an_edit_that_has_not_been_applied_yet()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = store.Load();
        store.SaveNow(settings);
        WriteEdit(directory, text => text.Replace("theme = System", "theme = Dark"));

        settings.RefreshSeconds = 50;
        store.SaveNow(settings);

        Assert.Contains("theme = Dark", File.ReadAllText(IniPath(directory)));
        Assert.Contains("\"refreshSeconds\": 50", File.ReadAllText(JsonPath(directory)));

        // Closed before the watcher ran: the next start still finds the edit.
        store.Dispose();
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();
        Assert.Equal("Dark", loaded.Theme);
    }

    [Fact]
    public async Task The_watcher_hands_over_an_edit_but_never_the_apps_own_writes()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = store.Load();
        store.EnsureIniFile(settings);
        var received = new List<string>();
        store.WatchIni(text =>
        {
            lock (received)
                received.Add(text);
        }, TimeSpan.FromMilliseconds(50));

        settings.RefreshSeconds = 50;
        store.SaveNow(settings);
        // Negative proof: the app's own write must not come back as an edit.
        await Task.Delay(400);
        lock (received)
            Assert.Empty(received);

        WriteEdit(directory, text => text.Replace("theme = System", "theme = Light"));
        await TestWait.UntilAsync(() =>
        {
            lock (received)
                return received.Count > 0;
        });

        lock (received)
            Assert.Contains("theme = Light", received[0]);
    }

    [Fact]
    public async Task An_applied_edit_is_rewritten_in_full_by_the_save_that_follows()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = store.Load();
        store.EnsureIniFile(settings);
        var applied = 0;
        store.WatchIni(text =>
        {
            Assert.Empty(SettingsIni.Parse(text, settings));
            store.SaveNow(settings);
            Interlocked.Increment(ref applied);
        }, TimeSpan.FromMilliseconds(50));

        // Only the one key left: the rest of the file comes back on the save.
        File.WriteAllText(IniPath(directory), "[general]\r\ntheme = Light\r\n");
        await TestWait.UntilAsync(() => Volatile.Read(ref applied) > 0);

        Assert.Equal("Light", settings.Theme);
        Assert.Equal(SettingsIni.Write(settings), File.ReadAllText(IniPath(directory)));
    }
}
