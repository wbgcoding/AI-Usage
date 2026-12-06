using System.Globalization;
using System.Text;
using AiUsage.Services;
using AiUsage.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.Stats;

/// <summary>The export of the statistics window: one button opens the export dialog (format, parts,
/// range and providers), then the save dialog; the file holds what that dialog chose, starting from what
/// the window shows for its range and filters.</summary>
public sealed partial class StatsViewModel
{
    /// <summary>Asks for format, parts, range and providers, starting from the given window scope; null when
    /// the user cancels. The window sets it to its own dialog owned by itself, tests to a fixed answer.</summary>
    internal Func<StatsExportScope, StatsExportChoice?> AskForExportChoice { get; set; } = scope => Views.ExportDialog.Ask(null, scope);

    /// <summary>Writes the figures of the range and providers the export dialog returned (the window's model,
    /// project and PC filters still apply) to one file the user picks (see <see cref="StatsExport"/>), in the format and with the
    /// parts the export dialog returned. Cancelling either dialog does nothing; a write failure shows
    /// the app's own error text, never a raw exception message.</summary>
    [RelayCommand]
    private void Export()
    {
        if (AskForExportChoice(WindowExportScope) is not { Parts: not StatsExportParts.None } choice)
            return;

        if (choice.Format == StatsExportFormat.Json)
            Export("json", rows => StatsExport.ToJson(rows), StatsExport.JsonFileEncoding, choice);
        else
            Export("csv", rows => StatsExport.ToCsv(rows), StatsExport.FileEncoding, choice);
    }

    private void Export(string extension, Func<IReadOnlyList<StatsExportRow>, string> format, Encoding encoding, StatsExportChoice choice)
    {
        var path = _askForSavePath($"ai-usage-stats-{DateTime.Now:yyyy-MM-dd}.{extension}");
        if (path is null)
            return;

        var loc = LocalizationService.Instance;
        try
        {
            File.WriteAllText(path, format(BuildExportRows(choice.Parts, choice.Scope)), encoding);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _showMessage(loc["StatsWindow.ExportFailed"]);
        }
    }

    /// <summary>The range and providers the window shows right now; the export dialog starts from them.
    /// The custom days are the applied ones, or the last 30 days while another range is set.</summary>
    internal StatsExportScope WindowExportScope
    {
        get
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var custom = SelectedRange == CustomRange ? (_customFrom, _customTo) : (RangeStart("Month", today), today);
            return new StatsExportScope(SelectedRange, custom.Item1, custom.Item2, [.. _selectedProviders]);
        }
    }

    /// <summary>The limits section of an export: the same quota history and aggregation the window's limits
    /// section uses, for the export's own days and providers (the window's held inputs when they cover the
    /// same days, else read from the history files).</summary>
    private List<StatsLimitGroupViewModel> ExportLimitGroups(DateOnly from, DateOnly to, IReadOnlyList<string> providers)
    {
        var inputs = HeldFor(from, to) ?? LoadLimitInputs(from, to);
        return BuildLimitGroups(inputs, LocalizationService.Instance, providers.Count == 0 ? ProviderCoverage.AllProviderIds : providers);
    }

    /// <summary>The export lines for <paramref name="scope"/> (null: the window's own range and providers),
    /// computed from the records in memory the way a rebuild computes the window: the window's model,
    /// project and PC filters still apply, the window itself is left as it is.</summary>
    internal IReadOnlyList<StatsExportRow> BuildExportRows(StatsExportParts parts = StatsExportParts.All, StatsExportScope? scope = null)
    {
        scope ??= WindowExportScope;
        var providers = scope.Providers;
        var filter = new RowFilter([.. providers], SelectedModelFilter, SelectedProjectFilter, SelectedMachineFilter);
        var all = filter.Apply(Merged(_sourceRecords));
        var period = ResolvePeriod(
            scope.Range, DateOnly.FromDateTime(DateTime.Now), scope.CustomFrom, scope.CustomTo, EarliestRecordDay(_sourceRecords));
        var (from, to) = (period.From, period.To);
        var inRange = all.Where(record => record.Day >= from && record.Day <= to).ToList();
        var previous = PreviousPeriod(all, period);
        var periodDayCount = PeriodDayCount(scope.Range, from, to, all);
        var figures = StatsAggregator.ComputeHeadlineFigures(
            inRange, previous, periodDayCount, period.HasPrevious ? period.PreviousTo.DayNumber - period.PreviousFrom.DayNumber + 1 : 0);
        var raw = _sourceRecords
            .Where(record => record.Day >= from && record.Day <= to
                && (providers.Count == 0 || providers.Contains(record.Provider))
                && (!HasModelFilter || ModelDisplayNames.Resolve(record.Model) == SelectedModelFilter)
                && (!HasProjectFilter || MatchesProject(Aliases.Resolve(record.Project)))
                && (!HasMachineFilter || StatsAggregator.MachineKey(record.Machine) == SelectedMachineFilter))
            .ToList();
        List<StatsLimitGroupViewModel> limits = parts.HasFlag(StatsExportParts.Totals) ? ExportLimitGroups(from, to, providers) : [];
        var quota = parts.HasFlag(StatsExportParts.QuotaHistory) ? QuotaHistoryRows(from, to, providers) : null;
        return StatsExportBuilder.Build(new StatsExportData(
            inRange,
            previous,
            raw,
            StatsAggregator.SessionsInRange(filter.Apply(Merged(_allSessions)), from, to),
            figures,
            periodDayCount,
            limits,
            Aliases,
            new StatsCostView(_cost),
            quota,
            ProjectNames()), parts);
    }

    /// <summary>The quota_history lines: every reading of the days from <paramref name="from"/> to
    /// <paramref name="to"/> for the accounts of the chosen providers (all accounts when no provider is
    /// narrowed down, which is also the only way to reach a provider the token index does not cover). The
    /// model, project and PC filters do not apply: a quota reading has neither. Oldest first per history file.</summary>
    private List<StatsExportRow> QuotaHistoryRows(DateOnly from, DateOnly to, IReadOnlyList<string> providers)
    {
        var (start, end) = LimitWindow(from, to);
        var rows = new List<StatsExportRow>();
        foreach (var key in QuotaHistoryAccounts())
        {
            if (providers.Count > 0 && !providers.Contains(ProviderRegistry.BaseProviderId(key)))
                continue;

            foreach (var id in MainViewModel.HistoryIdsOf(key))
            {
                foreach (var point in LoadHistory(id, start, end))
                {
                    var day = DateOnly.FromDateTime(point.Timestamp.LocalDateTime);
                    if (day < from || day > to)
                        continue;

                    rows.Add(new StatsExportRow("quota_history")
                    {
                        Label = point.Label ?? "",
                        Account = id,
                        Window = point.Window.ToString(),
                        TimestampUtc = point.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                        Percent = point.Percent.ToString(CultureInfo.InvariantCulture),
                        ResetsAtUtc = point.ResetsAt is { } resetsAt ? resetsAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : "",
                        TotalTokens = point.Tokens,
                    });
                }
            }
        }

        return rows;
    }
}
