using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsage.Stats;

/// <summary>The file format of the statistics export.</summary>
public enum StatsExportFormat
{
    Csv,
    Json,
}

/// <summary>The parts of the statistics export the user can pick; each covers a fixed set of section
/// names (see <see cref="StatsExportBuilder.PartOf"/>).</summary>
[Flags]
public enum StatsExportParts
{
    None = 0,

    /// <summary>total, by_provider, by_model, by_project, by_effort, top_projects, cache_split, figures, limits.</summary>
    Totals = 1,

    /// <summary>by_day, by_hour, by_weekday_hour.</summary>
    Timeline = 2,

    /// <summary>sessions.</summary>
    Sessions = 4,

    /// <summary>rows: one line per stored record.</summary>
    Rows = 8,

    All = Totals | Timeline | Sessions | Rows,
}

/// <summary>What the export dialog hands back: the format and the parts to write.</summary>
public sealed record StatsExportChoice(StatsExportFormat Format, StatsExportParts Parts)
{
    /// <summary>CSV with every part, what the dialog shows on its first open.</summary>
    public static StatsExportChoice Default { get; } = new(StatsExportFormat.Csv, StatsExportParts.All);
}

/// <summary>The state behind the export dialog's controls: one format, any set of parts, and whether
/// the export button is enabled (at least one part picked).</summary>
public sealed partial class StatsExportChoiceModel : ObservableObject
{
    public StatsExportChoiceModel(StatsExportChoice choice)
    {
        _format = choice.Format;
        _totals = choice.Parts.HasFlag(StatsExportParts.Totals);
        _timeline = choice.Parts.HasFlag(StatsExportParts.Timeline);
        _sessions = choice.Parts.HasFlag(StatsExportParts.Sessions);
        _rows = choice.Parts.HasFlag(StatsExportParts.Rows);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCsv), nameof(IsJson))]
    private StatsExportFormat _format;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _totals;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _timeline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _sessions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _rows;

    /// <summary>Bound to the CSV radio button; only a check changes the format, the uncheck that
    /// follows a click on the other button is ignored.</summary>
    public bool IsCsv
    {
        get => Format == StatsExportFormat.Csv;
        set
        {
            if (value)
                Format = StatsExportFormat.Csv;
        }
    }

    /// <summary>Bound to the JSON radio button, see <see cref="IsCsv"/>.</summary>
    public bool IsJson
    {
        get => Format == StatsExportFormat.Json;
        set
        {
            if (value)
                Format = StatsExportFormat.Json;
        }
    }

    public StatsExportParts Parts =>
        (Totals ? StatsExportParts.Totals : 0)
        | (Timeline ? StatsExportParts.Timeline : 0)
        | (Sessions ? StatsExportParts.Sessions : 0)
        | (Rows ? StatsExportParts.Rows : 0);

    /// <summary>False with nothing picked: an export with no section would be a header only.</summary>
    public bool CanExport => Parts != StatsExportParts.None;

    public StatsExportChoice ToChoice() => new(Format, Parts);
}
