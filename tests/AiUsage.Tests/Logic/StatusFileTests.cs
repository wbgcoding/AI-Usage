using System.Text.Json;
using AiUsage.Models;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public sealed class StatusFileTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly DisposableTestDirectory _directory = TestPaths.CreateDisposableDirectory("ai-usage-status-file");

    public void Dispose() => _directory.Dispose();

    private static StatusEntry Claude(string? account = null, ProviderStatus status = ProviderStatus.Ok) => new(
        "claude", "Claude", account, status,
        [
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2).AddMinutes(14), 300, new TokenUsage(1823457)),
            new UsageWindow("Window_Weekly", WindowKind.Weekly, 63, Now.AddDays(3).AddHours(4), 10080),
        ]);

    private static StatusEntry Codex(ProviderStatus status = ProviderStatus.Ok) => new(
        "codex", "Codex", null, status, [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 7, Now.AddMinutes(45), 300)]);

    [Fact]
    public void TheDocumentHasTheDocumentedShape()
    {
        var json = StatusFileWriter.BuildJson([Claude("Work")], Now);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(["version", "updated", "providers"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(Now, DateTimeOffset.Parse(root.GetProperty("updated").GetString()!));

        var provider = root.GetProperty("providers").EnumerateArray().Single();
        Assert.Equal(["id", "name", "account", "status", "windows"], provider.EnumerateObject().Select(p => p.Name));
        Assert.Equal("claude", provider.GetProperty("id").GetString());
        Assert.Equal("Claude", provider.GetProperty("name").GetString());
        Assert.Equal("Work", provider.GetProperty("account").GetString());
        Assert.Equal("ok", provider.GetProperty("status").GetString());

        var windows = provider.GetProperty("windows").EnumerateArray().ToList();
        Assert.Equal(2, windows.Count);
        Assert.Equal(["kind", "label", "usedPercent", "resetsAt", "tokens"], windows[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("fiveHour", windows[0].GetProperty("kind").GetString());
        Assert.Equal(42, windows[0].GetProperty("usedPercent").GetInt32());
        Assert.Equal(Now.AddHours(2).AddMinutes(14), DateTimeOffset.Parse(windows[0].GetProperty("resetsAt").GetString()!));
        Assert.Equal(1823457, windows[0].GetProperty("tokens").GetInt64());
        Assert.Equal("weekly", windows[1].GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, windows[1].GetProperty("tokens").ValueKind);
    }

    [Fact]
    public void AnAccountWithoutAFiveHourWindowListsOnlyItsWeeklyWindow()
    {
        var entry = new StatusEntry(
            "claude", "Claude", null, ProviderStatus.Ok,
            [new UsageWindow("Window_Weekly", WindowKind.Weekly, 31, Now.AddDays(3), 10080)]);

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var windows = document.RootElement.GetProperty("providers")[0].GetProperty("windows");
        Assert.Equal(1, windows.GetArrayLength());
        Assert.Equal("weekly", windows[0].GetProperty("kind").GetString());
    }

    [Fact]
    public void AMissingAccountNameAndResetTimeAreNull()
    {
        var entry = new StatusEntry("x", "X", null, ProviderStatus.Ok, [new UsageWindow("Other", WindowKind.Other, 1, null, null)]);

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var provider = document.RootElement.GetProperty("providers")[0];
        Assert.Equal(JsonValueKind.Null, provider.GetProperty("account").ValueKind);
        Assert.Equal(JsonValueKind.Null, provider.GetProperty("windows")[0].GetProperty("resetsAt").ValueKind);
        Assert.Equal("other", provider.GetProperty("windows")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public void AnExtraUsageBlockIsAnAddedKeyAndAbsentWithoutOne()
    {
        var plain = Claude();
        var withExtra = plain with { Extra = new ClaudeExtraUsage(true, 24.68, 12.34m, 50m, "USD") };

        using var without = JsonDocument.Parse(StatusFileWriter.BuildJson([plain], Now));
        using var with = JsonDocument.Parse(StatusFileWriter.BuildJson([withExtra], Now));

        Assert.False(without.RootElement.GetProperty("providers")[0].TryGetProperty("extra", out _));
        var extra = with.RootElement.GetProperty("providers")[0].GetProperty("extra");
        Assert.Equal(["enabled", "usedPercent", "used", "limit", "currency"], extra.EnumerateObject().Select(p => p.Name));
        Assert.True(extra.GetProperty("enabled").GetBoolean());
        Assert.Equal(25, extra.GetProperty("usedPercent").GetInt32());
        Assert.Equal(12.34m, extra.GetProperty("used").GetDecimal());
        Assert.Equal(50m, extra.GetProperty("limit").GetDecimal());
        Assert.Equal("USD", extra.GetProperty("currency").GetString());
    }

    [Fact]
    public void AnApiCreditBlockIsAnAddedKeyAndAbsentWithoutOne()
    {
        var plain = Claude();
        var withCredit = plain with { ApiCredit = new ClaudeApiCredit(18.40m, "USD") };

        using var without = JsonDocument.Parse(StatusFileWriter.BuildJson([plain], Now));
        using var with = JsonDocument.Parse(StatusFileWriter.BuildJson([withCredit], Now));

        Assert.False(without.RootElement.GetProperty("providers")[0].TryGetProperty("apiCredit", out _));
        var credit = with.RootElement.GetProperty("providers")[0].GetProperty("apiCredit");
        Assert.Equal(["amount", "currency"], credit.EnumerateObject().Select(p => p.Name));
        Assert.Equal(18.40m, credit.GetProperty("amount").GetDecimal());
        Assert.Equal("USD", credit.GetProperty("currency").GetString());
    }

    [Fact]
    public void AStaleApiCreditKeepsItsReadTimeAndSaysTheSignInExpired()
    {
        var readAt = Now.AddHours(-5);
        var credit = new ClaudeApiCredit(18.40m, "USD");
        var stale = Claude() with { ApiCredit = credit, ApiCreditInfo = new ApiCreditReading(credit, readAt, true, true) };
        var fresh = Claude() with { ApiCredit = credit, ApiCreditInfo = new ApiCreditReading(credit, Now, false, false) };

        using var staleDocument = JsonDocument.Parse(StatusFileWriter.BuildJson([stale], Now));
        using var freshDocument = JsonDocument.Parse(StatusFileWriter.BuildJson([fresh], Now));

        var old = staleDocument.RootElement.GetProperty("providers")[0].GetProperty("apiCredit");
        Assert.Equal(["amount", "currency", "readAt", "stale", "signInExpired"], old.EnumerateObject().Select(p => p.Name));
        Assert.Equal(StatusFileWriter.FormatTime(readAt), old.GetProperty("readAt").GetString());
        Assert.True(old.GetProperty("stale").GetBoolean());
        Assert.True(old.GetProperty("signInExpired").GetBoolean());
        var current = freshDocument.RootElement.GetProperty("providers")[0].GetProperty("apiCredit");
        Assert.Equal(StatusFileWriter.FormatTime(Now), current.GetProperty("readAt").GetString());
        Assert.False(current.GetProperty("stale").GetBoolean());
        Assert.False(current.GetProperty("signInExpired").GetBoolean());
    }

    [Fact]
    public void AGrantGoesIntoTheApiCreditBlock()
    {
        var expiry = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var entry = Claude() with { ApiCredit = new ClaudeApiCredit(99.71m, "USD", new ClaudeCreditGrant(100m, 99.71m, expiry)) };

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var grant = document.RootElement.GetProperty("providers")[0].GetProperty("apiCredit").GetProperty("grant");
        Assert.Equal(["granted", "remaining", "nextExpiry"], grant.EnumerateObject().Select(p => p.Name));
        Assert.Equal(100m, grant.GetProperty("granted").GetDecimal());
        Assert.Equal(99.71m, grant.GetProperty("remaining").GetDecimal());
        Assert.Equal(expiry, grant.GetProperty("nextExpiry").GetDateTimeOffset());
    }

    [Fact]
    public void TheGrantExpiryIsWrittenLikeEveryOtherTime()
    {
        var expiry = new DateTimeOffset(2026, 12, 1, 8, 30, 15, TimeSpan.Zero).AddTicks(1234567);
        var entry = Claude() with { ApiCredit = new ClaudeApiCredit(99.71m, "USD", new ClaudeCreditGrant(100m, 99.71m, expiry)) };

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var written = document.RootElement.GetProperty("providers")[0].GetProperty("apiCredit").GetProperty("grant").GetProperty("nextExpiry").GetString();
        Assert.Equal(StatusFileWriter.FormatTime(expiry), written);
    }

    [Fact]
    public void AnUnexpectedErrorWhileWritingIsLoggedAndNeverEscapes()
    {
        var logged = new List<string>();
        using var writer = new StatusFileWriter(() => throw new InvalidOperationException("no path"), TimeSpan.FromHours(1), logged.Add);
        writer.Schedule("{}");

        var error = Record.Exception(writer.Flush);

        Assert.Null(error);
        Assert.Contains("InvalidOperationException", Assert.Single(logged));
    }

    [Fact]
    public void ADisabledExtraUsageBlockWritesNullFigures()
    {
        var entry = Claude() with { Extra = new ClaudeExtraUsage(false, null, null, null, "USD") };

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var extra = document.RootElement.GetProperty("providers")[0].GetProperty("extra");
        Assert.False(extra.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, extra.GetProperty("usedPercent").ValueKind);
        Assert.Equal(JsonValueKind.Null, extra.GetProperty("limit").ValueKind);
    }

    [Theory]
    [InlineData(ProviderStatus.Ok, "ok")]
    [InlineData(ProviderStatus.Stale, "stale")]
    [InlineData(ProviderStatus.Failed, "failed")]
    [InlineData(ProviderStatus.NotSignedIn, "signin")]
    [InlineData(ProviderStatus.Blocked, "signin")]
    [InlineData(ProviderStatus.SourceUnavailable, "unavailable")]
    [InlineData(ProviderStatus.NoLocalData, "unavailable")]
    public void EveryProviderStateMapsToOneStatusWord(ProviderStatus status, string word) =>
        Assert.Equal(word, StatusFileWriter.StatusWord(status));

    [Fact]
    public void TwoProvidersPrintOneLineEach()
    {
        var json = StatusFileWriter.BuildJson([Claude(), Codex()], Now);

        var lines = StatusCommand.FormatLines(json, Now);

        Assert.Equal(["Claude 42% 5h (2h 14m) · 63% week (3d 4h)", "Codex 7% 5h (45m)"], lines);
    }

    [Fact]
    public void AnOwnAccountNameFollowsTheProviderName()
    {
        var lines = StatusCommand.FormatLines(StatusFileWriter.BuildJson([Claude("Work")], Now), Now);

        Assert.StartsWith("Claude (Work) 42% 5h", Assert.Single(lines!));
    }

    [Fact]
    public void AProviderWithoutNumbersSaysWhatToDo()
    {
        var signedOut = new StatusEntry("codex", "Codex", null, ProviderStatus.NotSignedIn, []);
        var failed = Claude(status: ProviderStatus.Failed);

        var lines = StatusCommand.FormatLines(StatusFileWriter.BuildJson([signedOut, failed], Now), Now);

        Assert.Equal(["Codex: sign in needed", "Claude 42% 5h (2h 14m) · 63% week (3d 4h) [failed]"], lines);
    }

    [Fact]
    public void AnOldFileSaysHowOldItIs()
    {
        var json = StatusFileWriter.BuildJson([Codex()], Now);

        var lines = StatusCommand.FormatLines(json, Now.AddHours(3).AddMinutes(5));

        Assert.Equal("Codex 7% 5h · data 3h 5m old", Assert.Single(lines!));
    }

    [Fact]
    public void AFreshFileAddsNoAgeNote()
    {
        var lines = StatusCommand.FormatLines(StatusFileWriter.BuildJson([Codex()], Now), Now.AddMinutes(3));

        Assert.DoesNotContain("old", Assert.Single(lines!));
    }

    [Theory]
    [InlineData("{ \"kind\": \"fiveHour\" }")]
    [InlineData("{ \"kind\": \"fiveHour\", \"usedPercent\": \"12\" }")]
    [InlineData("{ \"kind\": \"fiveHour\", \"usedPercent\": 12.5 }")]
    public void AWindowWithoutAUsableUsedPercentIsSkippedAndTheValidOneStays(string brokenWindow)
    {
        var json = "{ \"version\": " + StatusFileWriter.FormatVersion + ", \"providers\": [ { \"name\": \"Claude\", \"status\": \"ok\", \"windows\": ["
            + brokenWindow + ", { \"kind\": \"weekly\", \"usedPercent\": 63 } ] } ] }";
        File.WriteAllText(StatusFileWriter.PathIn(_directory.Path), json);
        var output = new StringWriter();

        var exitCode = StatusCommand.Run(["--status"], _directory.Path, Now, output);

        Assert.Equal(0, exitCode);
        Assert.Equal("Claude 63% week", output.ToString().Trim());
    }

    [Fact]
    public void AMissingFileExitsWithOneAndSaysSo()
    {
        var output = new StringWriter();

        var exitCode = StatusCommand.Run(["--status"], _directory.Path, Now, output);

        Assert.Equal(1, exitCode);
        Assert.Equal("AI-Usage has not written a status yet.", output.ToString().Trim());
    }

    [Fact]
    public void TheStatusSwitchPrintsTheFileLinesAndExitsWithZero()
    {
        File.WriteAllText(StatusFileWriter.PathIn(_directory.Path), StatusFileWriter.BuildJson([Claude(), Codex()], Now));
        var output = new StringWriter();

        var exitCode = StatusCommand.Run(["--status"], _directory.Path, Now, output);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            ["Claude 42% 5h (2h 14m) · 63% week (3d 4h)", "Codex 7% 5h (45m)"],
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void AReaderThatClosesEarlyEndsTheRunWithOneInsteadOfThrowing()
    {
        File.WriteAllText(StatusFileWriter.PathIn(_directory.Path), StatusFileWriter.BuildJson([Claude(), Codex()], Now));
        var output = new BrokenPipeWriter(failOnCall: 2);

        var exitCode = StatusCommand.Run(["--status"], _directory.Path, Now, output);

        Assert.Equal(1, exitCode);
        Assert.Equal(2, output.Calls);
    }

    private sealed class BrokenPipeWriter(int failOnCall) : StringWriter
    {
        public int Calls { get; private set; }

        public override void WriteLine(string? value)
        {
            if (++Calls >= failOnCall)
                throw new IOException("The pipe is being closed.");
            base.WriteLine(value);
        }
    }

    [Fact]
    public void TheJsonSwitchPrintsTheFileItself()
    {
        var json = StatusFileWriter.BuildJson([Codex()], Now);
        File.WriteAllText(StatusFileWriter.PathIn(_directory.Path), json);
        var output = new StringWriter();

        var exitCode = StatusCommand.Run(["--status", "--json"], _directory.Path, Now, output);

        Assert.Equal(0, exitCode);
        Assert.Equal(json, output.ToString().TrimEnd());
    }

    [Fact]
    public void AnUnreadableFileExitsWithOne()
    {
        File.WriteAllText(StatusFileWriter.PathIn(_directory.Path), "{ not json");
        var output = new StringWriter();

        var exitCode = StatusCommand.Run(["--status"], _directory.Path, Now, output);

        Assert.Equal(1, exitCode);
        Assert.Equal(StatusCommand.UnreadableMessage, output.ToString().Trim());
    }

    [Theory]
    [InlineData("--status", true)]
    [InlineData("--STATUS", true)]
    [InlineData("--tray", false)]
    public void OnlyTheStatusSwitchIsRecognised(string arg, bool expected) =>
        Assert.Equal(expected, StatusCommand.IsRequested([arg]));

    [Theory]
    [InlineData(20, "<1m")]
    [InlineData(9 * 60, "9m")]
    [InlineData(3600, "1h")]
    [InlineData(2 * 3600 + 14 * 60, "2h 14m")]
    [InlineData(24 * 3600, "1d")]
    [InlineData(3 * 86400 + 4 * 3600 + 30 * 60, "3d 4h")]
    public void ASpanIsWrittenInTheTwoLargestUnits(int seconds, string expected) =>
        Assert.Equal(expected, StatusCommand.FormatSpan(TimeSpan.FromSeconds(seconds)));

    [Fact]
    [Trait("Speed", "Slow")]
    public void AReaderNeverSeesAHalfWrittenFile()
    {
        var path = StatusFileWriter.PathIn(_directory.Path);
        StatusFileWriter.WriteAtomic(path, StatusFileWriter.BuildJson([Claude()], Now));
        var big = StatusFileWriter.BuildJson(Enumerable.Repeat(Claude("Work"), 200), Now);
        var small = StatusFileWriter.BuildJson([Codex()], Now);
        using var stop = new CancellationTokenSource();
        var failures = 0;
        var reads = 0;

        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var document = JsonDocument.Parse(stream);
                    Interlocked.Increment(ref reads);
                }
                catch (JsonException)
                {
                    Interlocked.Increment(ref failures);
                }
                catch (IOException)
                {
                    // The swap itself may briefly refuse an open; a half document is the failure that counts.
                }
            }
        });

        // Writes go on until the reader has really raced them: a slow build machine may start the
        // reader thread only after a fixed number of writes is already over.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        for (var i = 0; i < 200 || (Volatile.Read(ref reads) < 50 && DateTime.UtcNow < deadline); i++)
            StatusFileWriter.WriteAtomic(path, i % 2 == 0 ? big : small);
        stop.Cancel();
        reader.Wait();

        Assert.Equal(0, failures);
        Assert.True(reads >= 50, $"the reader finished only {reads} reads while the file was being swapped");
        Assert.Empty(Directory.GetFiles(_directory.Path, "*.tmp"));
    }

    [Fact]
    public void TheDocumentIsWrittenThroughTheSharedAtomicWriter()
    {
        var source = SourceScan.Read("src", "AiUsage", "Services", "StatusFileWriter.cs");

        Assert.Contains("AtomicFile.WriteAllBytes(", source);
        Assert.DoesNotContain("File.WriteAllText(", source);
    }

    [Fact]
    public void AReaderThatHoldsTheFileForAMomentOnlyDelaysTheSwap()
    {
        var path = StatusFileWriter.PathIn(_directory.Path);
        StatusFileWriter.WriteAtomic(path, "old");
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Its own thread, not the pool: a busy test run must not keep the reader holding past the retries.
        var release = new Thread(() =>
        {
            Thread.Sleep(60);
            holder.Dispose();
        }) { IsBackground = true };
        release.Start();

        StatusFileWriter.WriteAtomic(path, "new");

        release.Join();
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_directory.Path, "*.tmp"));
    }

    [Fact]
    public void SchedulingSeveralTimesWritesOnlyTheNewestDocument()
    {
        var path = StatusFileWriter.PathIn(_directory.Path);
        using var writer = new StatusFileWriter(() => path, TimeSpan.FromHours(1));

        writer.Schedule("first");
        writer.Schedule("second");
        Assert.False(File.Exists(path));
        writer.Flush();

        Assert.Equal("second", File.ReadAllText(path));
    }

    [Fact]
    public void DisposingWritesWhatIsStillPending()
    {
        var path = StatusFileWriter.PathIn(_directory.Path);
        var writer = new StatusFileWriter(() => path, TimeSpan.FromHours(1));
        writer.Schedule("last words");

        writer.Dispose();

        Assert.Equal("last words", File.ReadAllText(path));
    }

    [Fact]
    public void ADebouncedWriteLandsOnItsOwn()
    {
        var path = StatusFileWriter.PathIn(_directory.Path);
        using var writer = new StatusFileWriter(() => path, TimeSpan.FromMilliseconds(30));

        writer.Schedule("auto");

        // A full parallel run can hold the timer thread back for seconds, and a read can meet the swap
        // itself, so the wait polls for the finished content instead of the bare file.
        var landed = SpinWait.SpinUntil(() => ReadOrNull(path) == "auto", TimeSpan.FromSeconds(30));
        Assert.True(landed, $"the debounced write did not land, file holds: {ReadOrNull(path) ?? "nothing"}");
    }

    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    [Fact]
    public void AFolderThatCannotBeWrittenCostsOnlyThatUpdate()
    {
        var blocker = Path.Combine(_directory.Path, "blocked");
        File.WriteAllText(blocker, "a file where the folder should be");
        var logged = new List<string>();
        using var writer = new StatusFileWriter(() => Path.Combine(blocker, "status.json"), TimeSpan.FromHours(1), logged.Add);

        writer.Schedule("x");
        writer.Flush();

        Assert.Single(logged);
    }

    [Fact]
    public void LabelsAreEnglishWhateverLanguageTheWindowShows()
    {
        var entry = new StatusEntry("copilot", "Copilot", null, ProviderStatus.Ok,
        [
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 1, null, 300),
            new UsageWindow("Window_CopilotCompletions", WindowKind.Other, 0, null, null),
        ]);
        var german = LocalizationService.ResourceManagerFor("de");
        var culture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

        string json;
        using (LocalizationService.Enter(new LocalizationService.Captured(german, culture, culture, culture)))
            json = StatusFileWriter.BuildJson([entry], Now);

        using var document = JsonDocument.Parse(json);
        var windows = document.RootElement.GetProperty("providers")[0].GetProperty("windows");
        Assert.Equal("5 hours", windows[0].GetProperty("label").GetString());
        Assert.Equal("Completions", windows[1].GetProperty("label").GetString());
    }

    [Fact]
    public void WindowsAreWrittenFiveHourFirstThenWeeklyThenTheRest()
    {
        var entry = new StatusEntry("gemini", "Gemini", null, ProviderStatus.Ok,
        [
            new UsageWindow("B", WindowKind.Other, 3, null, null),
            new UsageWindow("Window_Weekly", WindowKind.Weekly, 2, null, 10080),
            new UsageWindow("A", WindowKind.Other, 4, null, null),
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 1, null, 300),
        ]);

        using var document = JsonDocument.Parse(StatusFileWriter.BuildJson([entry], Now));

        var windows = document.RootElement.GetProperty("providers")[0].GetProperty("windows").EnumerateArray()
            .Select(w => w.GetProperty("usedPercent").GetInt32());
        Assert.Equal([1, 2, 3, 4], windows);
    }
}
