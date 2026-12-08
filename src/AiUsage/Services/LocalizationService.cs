using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace AiUsage.Services;

/// <summary>
/// The one place every visible piece of text comes from. Deliberately bypasses the normal
/// ResourceManager satellite-assembly/culture-fallback mechanism: the resources of every language in
/// <see cref="Languages"/> (<c>Strings.resx</c> for English, <c>Strings.{code}.resx</c> for the rest)
/// are embedded straight into the main assembly (see AiUsage.csproj), each behind its own
/// <see cref="ResourceManager"/> instance, so switching languages is a plain lookup-table swap - no
/// thread culture, no satellite assembly resolution, nothing that could interact with number/date
/// formatting (those follow the OS regional format regardless of which UI language is picked here;
/// only the names of days and months follow the UI language, through <see cref="DisplayCulture"/>).
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    // Declared before Instance below: static field initializers run top-to-bottom in source order,
    // and Instance's own initializer runs this class's constructor immediately - which reads this
    // table via _active's own initializer (through ResourceManagerFor). Declaring Instance first
    // would leave the table still null at that point, throwing a NullReferenceException on the very
    // first lookup.
    //
    // The one place a language is registered - adding a language is one line here plus one resx
    // file. "System" carries no ResourceManager of its own: it is never a real language, only a
    // request to resolve one of the concrete entries below from the OS UI culture (see
    // ResourceManagerFor). Order matters: System first, English second, the rest alphabetical by
    // their own display name - LanguageChoices in SettingsViewModel is built straight from this list.
    public static readonly IReadOnlyList<LanguageOption> Languages =
    [
        new("System", "Language.System", null),
        new("en", "Language.English", new ResourceManager("AiUsage.Resources.Strings", typeof(LocalizationService).Assembly)),
        new("de", "Language.German", Manager("de")),
        new("es", "Language.Spanish", Manager("es")),
        new("fr", "Language.French", Manager("fr")),
        new("it", "Language.Italian", Manager("it")),
        new("nl", "Language.Dutch", Manager("nl")),
        new("pl", "Language.Polish", Manager("pl")),
        new("pt-BR", "Language.PortugueseBrazil", Manager("pt-BR")),
        new("ro", "Language.Romanian", Manager("ro")),
        new("tr", "Language.Turkish", Manager("tr")),
        new("ja", "Language.Japanese", Manager("ja")),
        new("zh-Hans", "Language.ChineseSimplified", Manager("zh-Hans")),
    ];

    private static ResourceManager Manager(string code) =>
        new($"AiUsage.Resources.Strings.{code}", typeof(LocalizationService).Assembly);

    /// <summary>The one instance every window/view-model binds against - same pattern as
    /// <see cref="ThemeService"/> applying to the one live <c>Application.Current</c>.</summary>
    public static LocalizationService Instance { get; } = new();

    // German until App.xaml.cs's own SetLanguage(settings.Language) call resolves the real choice at
    // startup - see the constructor comment below for why this is not "System" by default.
    private ResourceManager _active = ResourceManagerFor("de");

    public event PropertyChangedEventHandler? PropertyChanged;

    // Deliberately NOT "System"-by-default (see _active's own field comment above): every view model
    // that never runs inside a live App (every unit test in this project) would otherwise read
    // whichever language the machine running the test suite happens to have installed -
    // non-deterministic, and the tests assert on the German wording.
    private LocalizationService()
    {
    }

    /// <summary>"System" or a code from <see cref="Languages"/> (AppSettings.Language). "System" resolves
    /// once, at the moment this is called, from <see cref="CultureInfo.CurrentUICulture"/> - not
    /// re-evaluated later, so a language switch always needs an explicit call, never a background
    /// poll of the OS setting.</summary>
    public void SetLanguage(string language)
    {
        _active = ResourceManagerFor(language);
        // WPF's binding engine treats "Item[]" as "every indexer binding on this source may have
        // changed" - this is what makes a language switch apply to the whole open window at once,
        // with no window recreation and no per-control refresh call.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        ThemeService.RefreshFonts();
    }

    /// <summary>Empty for an unknown key rather than throwing - a placeholder tile must never crash
    /// the window over a typo'd resource key.</summary>
    public string this[string key] => (s_scope.Value?.Resources ?? _active).GetString(key, CultureInfo.InvariantCulture) ?? "";

    /// <summary>The active UI language's own display name ("English"/"Deutsch") - "System" resolved
    /// the same way <see cref="SetLanguage"/> already resolves it, never the literal setting value.
    /// Used by <see cref="SupportReport"/>, which has no other way to name the active language: it is
    /// handed only a tile list, exactly like every other view model reads this ambient singleton
    /// instead of a language parameter of its own.</summary>
    public string ActiveLanguageDisplayName => this[ActiveOption().LabelKey];

    /// <summary>The culture of the active UI language ("en", "de"), "System" resolved like <see
    /// cref="SetLanguage"/> does - for the one thing the resource files cannot hold: names the .NET
    /// calendar already knows (the days of the week).</summary>
    public CultureInfo ActiveCulture => s_scope.Value?.Language ?? FormatCultureFor(ActiveOption().Code);

    /// <summary>The code of the active UI language, "System" resolved.</summary>
    internal string ActiveCode => ActiveOption().Code;

    // Reads the active resources once, so a switch in between cannot leave the lookup without a match.
    private LanguageOption ActiveOption()
    {
        var active = s_scope.Value?.Resources ?? _active;
        return Languages.First(l => l.Resources == active);
    }

    private sealed record DisplayEntry(CultureInfo Regional, CultureInfo Language, CultureInfo Display);

    // Replaced whole, so a reader on another thread never sees half of an entry.
    private DisplayEntry? _display;

    /// <summary>The Windows regional format with the day and month names of the active UI language:
    /// what every date that names a weekday or month is written with, so a German UI on an English
    /// regional format reads "Montag", never "Monday", while its clock and numbers keep the regional
    /// format.</summary>
    public CultureInfo DisplayCulture
    {
        get
        {
            if (s_scope.Value is { } scoped)
                return scoped.Display;

            return DisplayFor(CultureInfo.CurrentCulture, ActiveCulture);
        }
    }

    private CultureInfo DisplayFor(CultureInfo regional, CultureInfo language)
    {
        if (_display is { } cached && ReferenceEquals(cached.Regional, regional) && ReferenceEquals(cached.Language, language))
            return cached.Display;

        var display = DisplayCultureFor(regional, language);
        _display = new DisplayEntry(regional, language, display);
        return display;
    }

    private static readonly AsyncLocal<Captured?> s_scope = new();

    /// <summary>The language and cultures as they stood at one moment, immutable, so work on another
    /// thread reads the same texts and names whatever is switched meanwhile.</summary>
    public sealed record Captured(ResourceManager Resources, CultureInfo Regional, CultureInfo Language, CultureInfo Display);

    /// <summary>Takes the current language and cultures. Call it on the window's thread.</summary>
    public Captured Capture()
    {
        var resources = _active;
        var language = FormatCultureFor(Languages.First(l => l.Resources == resources).Code);
        var regional = CultureInfo.CurrentCulture;
        return new Captured(resources, regional, language, DisplayFor(regional, language));
    }

    /// <summary>Makes this thread, and whatever it starts, read <paramref name="captured"/> through the
    /// service and format with its regional culture, until the returned scope is disposed.</summary>
    public static IDisposable Enter(Captured captured) => new Scope(captured);

    /// <summary>Like <see cref="Enter"/> with the English texts and invariant formatting, for
    /// machine-facing output such as the status file.</summary>
    public static IDisposable EnterEnglish()
    {
        var english = CultureInfo.GetCultureInfo("en");
        return Enter(new Captured(Languages.First(l => l.Code == "en").Resources!, CultureInfo.InvariantCulture, english, english));
    }

    private sealed class Scope : IDisposable
    {
        private readonly Captured? _previous = s_scope.Value;
        private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;

        public Scope(Captured captured)
        {
            s_scope.Value = captured;
            CultureInfo.CurrentCulture = captured.Regional;
        }

        public void Dispose()
        {
            s_scope.Value = _previous;
            CultureInfo.CurrentCulture = _previousCulture;
        }
    }

    /// <summary>The culture a language code stands for. zh-Hans is a script, not a region, and
    /// en/de need one for the regional defaults; every other code is used as it is.</summary>
    internal static CultureInfo FormatCultureFor(string code) => code switch
    {
        "zh-Hans" => CultureInfo.GetCultureInfo("zh-CN"),
        "en" => CultureInfo.GetCultureInfo("en-US"),
        "de" => CultureInfo.GetCultureInfo("de-DE"),
        _ => CultureInfo.GetCultureInfo(code),
    };

    internal static CultureInfo DisplayCultureFor(CultureInfo regional, CultureInfo language)
    {
        if (string.Equals(regional.TwoLetterISOLanguageName, language.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
            return regional;

        var culture = (CultureInfo)regional.Clone();
        var names = language.DateTimeFormat;
        var format = culture.DateTimeFormat;
        format.DayNames = names.DayNames;
        format.AbbreviatedDayNames = names.AbbreviatedDayNames;
        format.ShortestDayNames = names.ShortestDayNames;
        format.MonthNames = names.MonthNames;
        format.AbbreviatedMonthNames = names.AbbreviatedMonthNames;
        format.MonthGenitiveNames = names.MonthGenitiveNames;
        format.AbbreviatedMonthGenitiveNames = names.AbbreviatedMonthGenitiveNames;
        return CultureInfo.ReadOnly(culture);
    }

    // CurrentCulture, not InvariantCulture: numbers and dates embedded into a
    // format string follow the OS regional format, independent of which UI language is active.
    public string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, this[key], args);

    /// <summary>Formats a phrase whose noun depends on <paramref name="count"/>
    /// (<see cref="CountWord"/> picks the form).</summary>
    public string FormatCount(string key, double count, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, CountWord(key, count), args);

    /// <summary>The form of <paramref name="key"/> that <paramref name="count"/> needs
    /// (<see cref="PluralRules"/>): the singular under "<paramref name="key"/>.One", a Polish fraction
    /// under ".Fraction", the second plural form of Polish and Romanian under ".Few", every other
    /// count the key itself. A language whose noun does not change keeps only the key.</summary>
    public string CountWord(string key, double count)
    {
        var resources = s_scope.Value?.Resources ?? _active;
        var language = ActiveCulture;
        var suffix = PluralRules.UsesFractionForm(language, count) ? ".Fraction"
            : PluralRules.UsesOneForm(language, count) ? ".One"
            : PluralRules.UsesFewForm(language, count) ? ".Few"
            : null;
        return (suffix is null ? null : resources.GetString(key + suffix, CultureInfo.InvariantCulture)) ?? this[key];
    }

    /// <summary><see cref="CountWord"/> for a unit word a control was handed as text: the form for
    /// <paramref name="count"/> when <paramref name="word"/> is the active text of
    /// <paramref name="key"/>, else <paramref name="word"/> unchanged (empty stays empty).</summary>
    public string CountWord(string key, string word, double count) =>
        word.Length > 0 && word == this[key] ? CountWord(key, count) : word;

    private static ResourceManager? Concrete(string code) =>
        Languages.FirstOrDefault(l => l.Resources is not null &&
            string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase))?.Resources;

    /// <summary>Internal rather than private so a test can resolve a language without going
    /// through the shared instance.</summary>
    internal static ResourceManager ResourceManagerFor(string language)
    {
        // Case-insensitive: the setting itself always stores a lowercase code, but settings.json is
        // a plain text file, and a hand-typed "DE" should not silently fall through to "System".
        var concrete = Languages.FirstOrDefault(l =>
            l.Resources is not null && string.Equals(l.Code, language, StringComparison.OrdinalIgnoreCase));
        if (concrete is not null)
            return concrete.Resources!;

        // "System" (or anything unrecognised): the language Windows is displayed in right now, which
        // a user can change at any time - not the one Windows was set up with, which a fixed choice
        // would otherwise be stuck on. Falls back to the first registered language (English) when
        // that OS language has no resources of its own here.
        // Order: exact name, then each parent (zh-CN -> zh-Hans), then the two-letter code
        // (es-MX -> es). pt-PT matches nothing on purpose: it is not offered Brazilian Portuguese.
        var ui = CultureInfo.CurrentUICulture;
        for (var culture = ui; !string.IsNullOrEmpty(culture.Name); culture = culture.Parent)
        {
            var match = Concrete(culture.Name);
            if (match is not null)
                return match;
        }

        return Concrete(ui.TwoLetterISOLanguageName)
            ?? Languages.First(l => l.Resources is not null).Resources!;
    }
}

/// <summary>One registered UI language: its stored settings code, the resx key naming it in its own
/// picker, and the <see cref="ResourceManager"/> that answers lookups for it - null for "System",
/// which is never a real language of its own (see <see cref="LocalizationService.Languages"/>).</summary>
public sealed record LanguageOption(string Code, string LabelKey, ResourceManager? Resources);
