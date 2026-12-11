namespace AiUsage.Services;

/// <summary>
/// What the <c>--status</c> line shows, carried as switches on the command itself so the status line
/// needs nothing but its own command: <c>--providers claude,codex</c> keeps only those providers,
/// <c>--hide 5h,week,other,reset,account</c> leaves those parts out, <c>--one-line</c> joins every
/// provider into one line. No switch means everything, one line per provider.
/// </summary>
public sealed record StatusLineOptions
{
    internal const string ProvidersSwitch = "--providers";
    internal const string HideSwitch = "--hide";
    internal const string OneLineSwitch = "--one-line";

    /// <summary>The parts <see cref="HideSwitch"/> accepts.</summary>
    public const string FiveHour = "5h";
    public const string Weekly = "week";
    public const string OtherWindows = "other";
    public const string ResetTime = "reset";
    public const string Account = "account";

    public static readonly IReadOnlyList<string> Parts = [FiveHour, Weekly, OtherWindows, ResetTime, Account];

    public static StatusLineOptions Default { get; } = new();

    /// <summary>Base provider ids to show (see <see cref="ProviderRegistry.BaseProviderId"/>); empty = all.</summary>
    public IReadOnlyList<string> Providers { get; init; } = [];

    /// <summary>Parts of <see cref="Parts"/> left out.</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];

    public bool OneLine { get; init; }

    public bool Shows(string part) => !Hidden.Contains(part, StringComparer.OrdinalIgnoreCase);

    public bool ShowsProvider(string id) =>
        Providers.Count == 0 || Providers.Contains(ProviderRegistry.BaseProviderId(id), StringComparer.OrdinalIgnoreCase);

    /// <summary>The switches that differ from <see cref="Default"/>, ready to append to the command.</summary>
    public string ToArguments()
    {
        var parts = new List<string>();
        if (Providers.Count > 0)
            parts.Add($"{ProvidersSwitch} {string.Join(',', Providers)}");
        var hidden = Parts.Where(part => !Shows(part)).ToList();
        if (hidden.Count > 0)
            parts.Add($"{HideSwitch} {string.Join(',', hidden)}");
        if (OneLine)
            parts.Add(OneLineSwitch);
        return string.Join(' ', parts);
    }

    /// <summary>Reads the switches from the command line; an unknown value is ignored rather than
    /// failing the status line.</summary>
    public static StatusLineOptions Parse(IReadOnlyList<string> args)
    {
        var providers = new List<string>();
        var hidden = new List<string>();
        var oneLine = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, OneLineSwitch, StringComparison.OrdinalIgnoreCase))
                oneLine = true;
            else if (string.Equals(arg, ProvidersSwitch, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                providers.AddRange(Split(args[++i]));
            else if (string.Equals(arg, HideSwitch, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                hidden.AddRange(Split(args[++i]).Where(part => Parts.Contains(part, StringComparer.OrdinalIgnoreCase)));
        }
        return new StatusLineOptions { Providers = providers, Hidden = hidden, OneLine = oneLine };

        static IEnumerable<string> Split(string value) =>
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(v => v.ToLowerInvariant());
    }
}
