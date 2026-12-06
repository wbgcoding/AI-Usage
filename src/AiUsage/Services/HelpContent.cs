namespace AiUsage.Services;

/// <summary>One question of the in-app help and its answer.</summary>
public sealed record HelpEntry(string Id, string Question, string Answer);

/// <summary>
/// The text of the help window. It lives in code and not in the resource files on purpose: the
/// answers are written in English and German only, every other language shows the English ones,
/// which the per-language resource files (one key, twelve translations) cannot express. Both lists
/// carry the same ids in the same order; a test holds them in step.
/// </summary>
public static class HelpContent
{
    /// <summary>Entry id of the "an agent shows no numbers" answer.</summary>
    public const string NoNumbers = "no-numbers";

    /// <summary>Entry id of the "a tile says an agent is not answering" answer.</summary>
    public const string NotAnswering = "not-answering";

    public static IReadOnlyList<HelpEntry> English { get; } =
    [
        new("tokens-differ",
            "Another tool shows far more tokens than AI-Usage. Which one is right?",
            "Claude Code often writes the same response to its log several times. AI-Usage counts each response once; tools that add up every line count the repeats too."),
        new(NoNumbers,
            "An agent shows no numbers.",
            "Sign in under Settings > Providers. GitHub Copilot needs the GitHub CLI signed in: run gh auth login."),
        new(NotAnswering,
            "A tile says an agent is not answering or having problems.",
            "AI-Usage keeps the last numbers, dimmed, and retries on its own. If it lasts, open the status page of your agent from the reason shown on the tile."),
        new("battery",
            "Numbers update less often on battery.",
            "With \"Save energy on battery\" on, AI-Usage reads half as often on battery and uses only local sources in energy saver mode, with no price list or update downloads either. Switch it off under Settings > Refresh."),
        new("history-late",
            "My token history starts later than I expected.",
            "Only session logs that still exist can be read. Claude Code deletes them after 30 days by default; raise cleanupPeriodDays in its settings. Whatever AI-Usage has read once stays in its index."),
        new("smartscreen",
            "Windows warns before the first start.",
            "The downloads carry no paid code-signing certificate, so SmartScreen may show \"Windows protected your PC\". Compare the file with SHA256SUMS.txt, then choose More info > Run anyway. Updates inside the app install only with a valid signature."),
    ];

    public static IReadOnlyList<HelpEntry> German { get; } =
    [
        new("tokens-differ",
            "Ein anderes Programm zeigt viel mehr Tokens als AI-Usage. Welches stimmt?",
            "Claude Code schreibt dieselbe Antwort oft mehrfach in sein Protokoll. AI-Usage zählt jede Antwort einmal; Programme, die jede Zeile addieren, zählen die Wiederholungen mit."),
        new(NoNumbers,
            "Ein Agent zeigt keine Zahlen.",
            "Melde dich unter Einstellungen > Anbieter an. GitHub Copilot braucht die angemeldete GitHub CLI: führe gh auth login aus."),
        new(NotAnswering,
            "Eine Kachel sagt, ein Agent antwortet nicht oder hat Probleme.",
            "AI-Usage behält die letzten Zahlen, abgedunkelt, und versucht es von selbst wieder. Hält es an, öffne über den Grund auf der Kachel die Statusseite deines Agenten."),
        new("battery",
            "Die Zahlen aktualisieren sich im Akkubetrieb seltener.",
            "Ist \"Im Akkubetrieb Strom sparen\" an, liest AI-Usage im Akkubetrieb halb so oft und im Energiesparmodus nur lokale Quellen, ohne Preisliste und ohne Update-Downloads. Schalte es unter Einstellungen > Abruf aus."),
        new("history-late",
            "Mein Tokenverlauf beginnt später als erwartet.",
            "Nur noch vorhandene Sitzungsprotokolle lassen sich lesen. Claude Code löscht sie standardmäßig nach 30 Tagen; erhöhe cleanupPeriodDays in seinen Einstellungen. Was AI-Usage einmal gelesen hat, bleibt im Index."),
        new("smartscreen",
            "Windows warnt vor dem ersten Start.",
            "Die Downloads tragen kein bezahltes Signaturzertifikat, deshalb kann SmartScreen \"Der Computer wurde durch Windows geschützt\" zeigen. Vergleiche die Datei mit SHA256SUMS.txt und wähle dann Weitere Informationen > Trotzdem ausführen. Updates in der App werden nur mit gültiger Signatur installiert."),
    ];

    /// <summary>The German list for <c>de</c>, the English one for every other language code.</summary>
    public static IReadOnlyList<HelpEntry> For(string languageCode) =>
        string.Equals(languageCode, "de", StringComparison.OrdinalIgnoreCase) ? German : English;

    /// <summary>The entries for the language the app is showing right now.</summary>
    public static IReadOnlyList<HelpEntry> ForActiveLanguage() => For(LocalizationService.Instance.ActiveCode);
}
