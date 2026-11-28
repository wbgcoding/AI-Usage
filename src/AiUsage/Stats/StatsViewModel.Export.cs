using System.Text;
using AiUsage.Services;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.Stats;

/// <summary>The export of the statistics window: one button opens the export dialog (format and
/// parts), then the save dialog; the file holds what the window shows for its range and filters.</summary>
public sealed partial class StatsViewModel
{
    /// <summary>Asks for format and parts; null when the user cancels. The window sets it to its own
    /// dialog owned by itself, tests to a fixed answer.</summary>
    internal Func<StatsExportChoice?> AskForExportChoice { get; set; } = () => Views.ExportDialog.Ask(null);

    /// <summary>Writes everything the window computed for its current range, provider selection and
    /// filters to one file the user picks (see <see cref="StatsExport"/>), in the format and with the
    /// parts the export dialog returned. Cancelling either dialog does nothing; a write failure shows
    /// the app's own error text, never a raw exception message.</summary>
    [RelayCommand]
    private void Export()
    {
        if (AskForExportChoice() is not { Parts: not StatsExportParts.None } choice)
            return;

        if (choice.Format == StatsExportFormat.Json)
            Export("json", rows => StatsExport.ToJson(rows), StatsExport.JsonFileEncoding, choice.Parts);
        else
            Export("csv", rows => StatsExport.ToCsv(rows), StatsExport.FileEncoding, choice.Parts);
    }

    private void Export(string extension, Func<IReadOnlyList<StatsExportRow>, string> format, Encoding encoding, StatsExportParts parts)
    {
        var path = _askForSavePath($"ai-usage-stats-{DateTime.Now:yyyy-MM-dd}.{extension}");
        if (path is null)
            return;

        var loc = LocalizationService.Instance;
        try
        {
            File.WriteAllText(path, format(BuildExportRows(parts)), encoding);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _showMessage(loc["StatsWindow.ExportFailed"]);
        }
    }

    internal IReadOnlyList<StatsExportRow> BuildExportRows(StatsExportParts parts = StatsExportParts.All)
    {
        var scope = _exportScope;
        var from = scope?.From ?? DateOnly.MinValue;
        var to = scope?.To ?? DateOnly.MaxValue;
        var raw = _sourceRecords
            .Where(record => record.Day >= from && record.Day <= to
                && (!HasProviderFilter || _selectedProviders.Contains(record.Provider))
                && (!HasModelFilter || ModelDisplayNames.Resolve(record.Model) == SelectedModelFilter)
                && (!HasProjectFilter || MatchesProject(Aliases.Resolve(record.Project))))
            .ToList();
        return StatsExportBuilder.Build(new StatsExportData(
            _currentPeriodRecords,
            scope?.Previous ?? [],
            raw,
            StatsAggregator.SessionsInRange(ApplyFilters(_allSessions), from, to),
            scope?.Figures ?? default,
            scope?.PeriodDayCount ?? 1,
            LimitGroups,
            Aliases,
            new StatsCostView(_cost)), parts);
    }
}
