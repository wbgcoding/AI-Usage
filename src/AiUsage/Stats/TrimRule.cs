namespace AiUsage.Stats;

/// <summary>
/// Which stored token data a deletion ("trim") covers. A null field means any; the fields combine
/// with AND. <see cref="Machine"/> null = every PC, the empty string = this PC's own rows, any other
/// value = the label of an imported PC. <see cref="From"/> and <see cref="To"/> are local calendar
/// days, both inclusive, either may be open. With <see cref="Future"/> the rule also drops matching
/// rows that this PC indexes (or an import brings in) after the deletion; the day range only
/// describes the data that existed at the time.
/// </summary>
public sealed record TrimRule(
    string? Provider = null,
    DateOnly? From = null,
    DateOnly? To = null,
    string? Project = null,
    string? Model = null,
    string? Machine = null,
    bool Future = false);

/// <summary>What a rule would remove (or removed): token total over the usage rows, the number of
/// usage rows, the distinct days they fall on and the sessions. <see cref="Bytes"/> is the estimated
/// space the index file gives back (0 when not estimated).</summary>
public readonly record struct TrimPreview(long Tokens, long UsageRows, int Days, int Sessions, long Bytes = 0)
{
    public bool IsEmpty => UsageRows == 0 && Sessions == 0;
}

/// <summary>Outcome of <see cref="StatsStore.Delete"/>. <see cref="Succeeded"/> false = nothing was changed
/// (index unusable, locked, the safety copy could not be written, or an inverted day range).
/// A rule that matches nothing and has no future flag succeeds without storing a rule
/// (<see cref="RuleId"/> null).</summary>
public readonly record struct TrimResult(bool Succeeded, TrimPreview Removed, long? RuleId, string? BackupFile);

/// <summary>A rule as stored: when it was made, what it removed, the safety copy taken before it, and
/// whether it is the one deletion that can still be undone.</summary>
public sealed record StoredTrimRule(
    long Id,
    DateTimeOffset CreatedUtc,
    TrimRule Rule,
    long DeletedTokens,
    string BackupFile,
    bool Undoable);

/// <summary>The distinct values present in the index, for the pickers of a deletion dialog. Machines
/// holds the empty string for this PC's own rows (when there are any) followed by the labels of imported PCs.</summary>
public sealed record TrimChoices(
    IReadOnlyList<string> Providers,
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> Machines,
    DateOnly? FirstDay,
    DateOnly? LastDay);
