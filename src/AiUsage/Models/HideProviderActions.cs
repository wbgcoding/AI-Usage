namespace AiUsage.Models;

/// <summary>What Hide in a tile's menu does, as stored in <see cref="AppSettings.HideProviderAction"/>.</summary>
public static class HideProviderActions
{
    /// <summary>Ask each time whether the provider should also stop being read.</summary>
    public const string Ask = "Ask";

    /// <summary>Only remove the tile; the provider keeps being read.</summary>
    public const string HideOnly = "HideOnly";

    /// <summary>Remove the tile and switch the provider's reading off.</summary>
    public const string HideAndStop = "HideAndStop";

    public static readonly IReadOnlyList<string> All = [Ask, HideOnly, HideAndStop];

    /// <summary>The stored value when it is one of the three, otherwise <see cref="Ask"/> (a missing or
    /// hand-edited value never acts without asking).</summary>
    public static string Normalize(string? value) =>
        All.FirstOrDefault(action => string.Equals(action, value, StringComparison.OrdinalIgnoreCase)) ?? Ask;

    /// <summary>The word the settings file uses: ask, hide or stop.</summary>
    public static string ToIni(string? action) => Normalize(action) switch
    {
        HideOnly => "hide",
        HideAndStop => "stop",
        _ => "ask",
    };

    /// <summary>The action for a settings file word, or null when it is none of ask, hide, stop.</summary>
    public static string? FromIni(string value) => value.Trim().ToLowerInvariant() switch
    {
        "ask" => Ask,
        "hide" => HideOnly,
        "stop" => HideAndStop,
        _ => null,
    };
}
