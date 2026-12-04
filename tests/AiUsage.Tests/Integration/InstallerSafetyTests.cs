using Xunit;

namespace AiUsage.Tests;

/// <summary>Source checks on the installer scripts: a stalled runtime download ends the run, the
/// uninstall data question covers both data folders, and "app is running" means the app's own window.
/// The scripts cannot be executed in a unit test (a download, a real uninstall), so what they must
/// contain is pinned here and the behaviour is checked on the test machine.</summary>
[Trait("Layer", "Integration")]
public class InstallerSafetyTests
{
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot.Find(), .. parts]));

    [Fact]
    public void Setup_requires_Windows_11_22H2_or_later()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot.Find(), "installer", "AiUsage.iss"));

        Assert.Contains("MinVersion=10.0.22621", lines);
    }

    [Fact]
    public void The_runtime_download_reads_with_a_stall_limit_and_an_overall_deadline()
    {
        var script = Read("installer", "RuntimeSetup.ps1");

        Assert.Contains("$StallSeconds = 60", script);
        Assert.Contains("$DownloadLimitMinutes = 10", script);
        // The wait on the read is bounded; the cancellation token of the read is not trusted.
        Assert.Contains("$task = $Stream.ReadAsync($Buffer, 0, $Buffer.Length)", script);
        Assert.Contains("$task.Wait($StallSeconds * 1000)", script);
        Assert.DoesNotContain("CancellationTokenSource", script);
        Assert.Contains("[DateTime]::UtcNow -gt $deadline", script);
        // The blocking read that had no limit is gone.
        Assert.DoesNotContain("$source.Read($buffer", script);
    }

    [Fact]
    public void The_download_loop_uses_the_limited_read()
    {
        var script = Read("installer", "RuntimeSetup.ps1");

        Assert.Contains("Read-WithTimeout $source $buffer", script);
    }

    [Fact]
    public void The_uninstall_data_choice_removes_the_roaming_and_the_local_folder_and_names_both()
    {
        var iss = Read("installer", "AiUsage.iss");

        Assert.Contains("DelTree(DataDir, True, True, True);", iss);
        Assert.Contains("DelTree(LocalDir, True, True, True);", iss);
        Assert.Contains("LocalDir := ExpandConstant('{localappdata}\\{#AppName}');", iss);
        foreach (var language in new[] { "en", "de" })
        {
            var line = iss.Split('\n').Single(l => l.StartsWith(language + ".RemoveDataQuestion=", StringComparison.Ordinal));
            Assert.Contains("%APPDATA%", line);
            Assert.Contains("%LOCALAPPDATA%", line);
        }

        Assert.Contains(@"en.RemoveDataQuestion=Also remove {#AppName}'s saved settings, history and browser sign-ins for the current user (%APPDATA%\{#AppName}\ and %LOCALAPPDATA%\{#AppName}\)?", iss);
        Assert.Contains(@"de.RemoveDataQuestion=Sollen auch die gespeicherten Einstellungen, der Verlauf und die Browser-Anmeldungen von {#AppName} für den aktuellen Benutzer (%APPDATA%\{#AppName}\ und %LOCALAPPDATA%\{#AppName}\) entfernt werden?", iss);
    }

    [Fact]
    public void The_uninstall_reads_the_moved_data_folder_before_deleting_and_removes_only_the_apps_own_entries()
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");

        var pointer = iss.IndexOf("MovedDir := MovedDataDir(", StringComparison.Ordinal);
        var deleteDefault = iss.IndexOf("DelTree(DataDir, True, True, True);", StringComparison.Ordinal);
        Assert.True(pointer > 0 && pointer < deleteDefault, "the pointer file must be read before the default folder is deleted");
        Assert.Contains("RemoveOwnDataEntries(MovedDir);", iss);

        // The moved folder is never deleted as a tree, and nothing is deleted without the marker.
        Assert.DoesNotContain("DelTree(MovedDir", iss);
        Assert.DoesNotContain("DelTree(Folder", iss);
        Assert.DoesNotContain("DelTree(Sub", iss);
        Assert.DoesNotContain("DeleteOwnFiles(Folder, '', ", iss);
        Assert.Contains("DataMarkerFile = '" + AiUsage.Storage.AppPaths.DataMarkerFileName + "';", iss);
        var entries = Body(iss, "procedure RemoveOwnDataEntries");
        var guard = entries.IndexOf("HasDataMarker(Folder)", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < entries.IndexOf("RemoveOwnEntries(Folder, False);", StringComparison.Ordinal));
        // The marker goes after the contents, the folder itself last and only when empty.
        var marker = entries.IndexOf("DeleteOwnFile(Folder, DataMarkerFile);", StringComparison.Ordinal);
        Assert.True(marker >= 0 && marker < entries.IndexOf("RemoveDir(Folder);", StringComparison.Ordinal));

        var files = Body(iss, "procedure DeleteOwnDataFiles");
        foreach (var name in new[] { "settings.json", "settings.json.bak", "stats.db", "stats.db-wal", "stats.db-shm", "stats.db-journal", "notifications.json", "status.json", "project-colors.json", "location" + ".txt", "toast-icon.png", "restore-source.zip" })
            Assert.Contains($"DeleteOwnFile(Folder, '{name}');", files);
        Assert.Contains("DeleteOwnFiles(Folder, 'history-', '.jsonl', NameChars, '', 1, 100);", files);

        // Sub-folders are emptied by the app's own file names and then removed, never walked recursively.
        var sub = Body(iss, "procedure RemoveOwnSubFolder");
        Assert.Contains("DeleteOwnFile(Sub, 'app.log');", sub);
        Assert.Contains("RemoveDir(Sub);", sub);
        var all = Body(iss, "procedure RemoveOwnEntries");
        foreach (var folder in new[] { "logs", "restore-staging", "cache", "stats-backups", "before-restore-*", "second-instance" })
            Assert.Contains($"'{folder}'", all);

        // The weekly index copies, the set-aside damaged files and the unreadable journal go as well.
        Assert.Contains("DeleteOwnFiles(Sub, 'stats-', '.db', DateChars, '', 10, 10);", sub);
        Assert.Contains("DeleteOwnFiles(Sub, 'stats-', '.db.tmp-wal', DateChars, '', 10, 10);", sub);
        Assert.Contains("DeleteOwnCorruptCopies(Folder, 'settings.json');", files);
        Assert.Contains("DeleteOwnCorruptCopies(Folder, 'stats.db');", files);
        Assert.Contains("DeleteOwnFile(Folder, 'restore-journal.json.bad');", files);
        var corrupt = Body(iss, "procedure DeleteOwnCorruptCopies");
        Assert.Contains("Name + '.corrupt-', '', CorruptChars", corrupt);
        Assert.Contains("Name + '.corrupt-', '-journal', CorruptChars", corrupt);
    }

    [Fact]
    public void The_uninstall_refuses_a_pointer_to_a_root_the_profile_or_the_system_folders()
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");
        var pointer = Body(iss, "function MovedDataDir");

        Assert.Contains("ExpandFileName(Path)", pointer);
        Assert.Contains("ExtractFileDrive(Path)", pointer);
        Assert.Contains("GetEnv('USERPROFILE')", pointer);
        Assert.Contains("ExpandConstant('{win}')", pointer);
        Assert.Contains("GetEnv('ProgramFiles')", pointer);
        Assert.Contains("ExpandConstant('{commonappdata}')", pointer);
        Assert.Contains("IsSameOrUnder(DataDir, Path)", pointer);
    }

    private static string Body(string iss, string header)
    {
        var start = iss.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start > 0, header);
        var end = iss.IndexOf("\nend;", start, StringComparison.Ordinal);
        return iss[start..end];
    }

    [Fact]
    public void The_readme_describes_the_uninstall_question()
    {
        var readme = Read("README.md");

        Assert.DoesNotContain("Uninstalling keeps your data.", readme);
        Assert.Contains("Uninstalling asks whether to remove your data too", readme);
    }

    [Fact]
    public void Setups_temp_log_is_removed_after_it_was_copied_out_and_in_portable_mode()
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");

        var step = Body(iss, "procedure CurStepChanged");
        Assert.Contains("LogCopiedOut := True;", step);
        var deinit = Body(iss, "procedure DeinitializeSetup");
        Assert.Contains("if not (LogCopiedOut or IsPortableMode) then", deinit);
        Assert.Contains("Remove-Item -LiteralPath $p", deinit);
        // The log is still open while Setup runs: removal is retried from a detached hidden process.
        Assert.Contains("ewNoWait", deinit);
        Assert.Contains("SW_HIDE", deinit);
        Assert.DoesNotContain("gone once the process exits", iss);
    }

    [Fact]
    public void The_uninstall_closes_the_app_only_after_the_confirmation_question()
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");

        // InitializeUninstall runs before the question: closing the app there ended it even when the answer was No.
        Assert.DoesNotContain("function InitializeUninstall", iss);
        var step = Body(iss, "procedure CurUninstallStepChanged");
        var close = step.IndexOf("if CurUninstallStep = usUninstall then", StringComparison.Ordinal);
        Assert.True(close >= 0);
        Assert.Contains("if not FreeProgramFile(ExpandConstant('{app}\\{#AppExeName}')) then", step[close..]);
        // A failed close is not ignored.
        Assert.Contains("Log('The running copy could not be closed before the uninstall.');", step);
    }

    [Fact]
    public void The_exit_event_is_signalled_only_when_a_process_runs_from_the_exe_being_replaced()
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");

        var free = Body(iss, "function FreeProgramFile");
        var running = free.IndexOf("if IsCopyRunningFrom(Exe) then", StringComparison.Ordinal);
        var signal = free.IndexOf("AskAppToQuit", StringComparison.Ordinal);
        Assert.True(running >= 0 && running < signal, "the event is guarded by the path check");
        var check = Body(iss, "function IsCopyRunningFrom");
        Assert.Contains("$_.Path -eq $p", check);
    }

    [Theory]
    [InlineData("before-restore-20261010-120000", true)]
    [InlineData("before-restore-20261010-120000-7", true)]
    [InlineData("before-restore-20261010-120000-123", true)]
    [InlineData("before-restore-20261010-120000-1234", false)]
    [InlineData("before-restore-20261010-120000-12x", false)]
    [InlineData("before-restore-20261010-120000-12 and more", false)]
    [InlineData("before-restore-20261010-1200", false)]
    public void The_set_aside_name_check_mirrors_the_names_the_restore_writes(string name, bool expected)
    {
        var iss = Read("installer", "AiUsage.iss").Replace("\r\n", "\n");
        var body = Body(iss, "function IsSetAsideName");

        // The Pascal check is ported 1:1 here so a regression in its shape shows up; the length cap is pinned in the source.
        Assert.Contains("(Length(Rest) <= 19) and (Rest[16] = '-')", body);
        Assert.Equal(expected, SetAsideName(name));

        static bool SetAsideName(string name)
        {
            const string prefix = "before-restore-";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var rest = name[prefix.Length..];
            if (rest.Length < 15 || rest[8] != '-') return false;
            if (!rest[..8].All(char.IsAsciiDigit) || !rest.Substring(9, 6).All(char.IsAsciiDigit)) return false;
            if (rest.Length == 15) return true;
            var tail = rest.Length > 16 ? rest.Substring(16, Math.Min(3, rest.Length - 16)) : "";
            return rest.Length <= 19 && rest[15] == '-' && tail.Length is >= 1 and <= 3 && tail.All(char.IsAsciiDigit);
        }
    }

    [Fact]
    public void The_app_counts_as_running_only_for_a_window_of_its_own_wpf_host()
    {
        var iss = Read("installer", "AiUsage.iss");

        Assert.Contains("AppWasRunning := IsAppWindowOpen;", iss);
        Assert.Contains("Pos('HwndWrapper[{#AppName}', Copy(ClassName, 1, Len)) = 1", iss);
        // Every window of that title is looked at, not just the first one Windows finds.
        Assert.Contains("FindWindowExW(0, Wnd, 0, '{#AppName}')", iss);
        Assert.DoesNotContain("AppWasRunning := FindWindowA", iss);
    }
}
