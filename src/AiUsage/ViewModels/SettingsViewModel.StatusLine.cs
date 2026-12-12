using System.Collections.ObjectModel;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsage.ViewModels;

/// <summary>One switch of the status line builder: a provider or a part of the line.</summary>
public sealed partial class StatusLineToggle : ObservableObject
{
    private readonly Action _changed;
    private readonly string? _labelKey;

    internal StatusLineToggle(string key, string label, string? labelKey, bool isOn, Action changed)
    {
        Key = key;
        _labelKey = labelKey;
        this.label = label;
        this.isOn = isOn;
        _changed = changed;
    }

    public string Key { get; }

    [ObservableProperty]
    private string label;

    [ObservableProperty]
    private bool isOn;

    private bool _loading;

    partial void OnIsOnChanged(bool value)
    {
        if (!_loading)
            _changed();
    }

    internal void RefreshLabel()
    {
        if (_labelKey is not null)
            Label = LocalizationService.Instance[_labelKey];
    }

    internal void Set(bool on)
    {
        // Loading stored values must not count as a user change.
        _loading = true;
        try
        {
            IsOn = on;
        }
        finally
        {
            _loading = false;
        }
    }
}

public partial class SettingsViewModel
{
    private static readonly (string Part, string LabelKey)[] StatusLinePartLabels =
    [
        (StatusLineOptions.FiveHour, "Settings.StatusLine.Part.FiveHour"),
        (StatusLineOptions.Weekly, "Settings.StatusLine.Part.Weekly"),
        (StatusLineOptions.OtherWindows, "Settings.StatusLine.Part.Other"),
        (StatusLineOptions.ResetTime, "Settings.StatusLine.Part.Reset"),
        (StatusLineOptions.Account, "Settings.StatusLine.Part.Account"),
    ];

    private ObservableCollection<StatusLineToggle>? _statusLineProviders;
    private ObservableCollection<StatusLineToggle>? _statusLineParts;

    /// <summary>One switch per provider the status line may show.</summary>
    public ObservableCollection<StatusLineToggle> StatusLineProviderToggles => _statusLineProviders ??= BuildStatusLineProviders();

    /// <summary>One switch per part of the line (windows, reset time, account name).</summary>
    public ObservableCollection<StatusLineToggle> StatusLinePartToggles => _statusLineParts ??= BuildStatusLineParts();

    /// <summary>Whether the copied line joins every provider into one line.</summary>
    public bool StatusLineOneLine
    {
        get => _settings.StatusLineOneLine;
        set
        {
            if (_settings.StatusLineOneLine == value)
                return;
            _settings.StatusLineOneLine = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLinePreview));
            _store.RequestSave(_settings);
        }
    }

    /// <summary>What Claude Code would print with the current choices: the real status file when it
    /// yields a line, else a sample, so the effect of every switch is visible before copying.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Bound from XAML against this instance; depends on the instance's settings.")]
    public string StatusLinePreview => BuildStatusLinePreview(ReadStatusFile(), DateTimeOffset.Now, StatusLineOptions);

    internal static string BuildStatusLinePreview(string? statusJson, DateTimeOffset now, StatusLineOptions options)
    {
        if (statusJson is not null && StatusCommand.FormatLines(statusJson, now, options) is { Count: > 0 } real)
            return string.Join(Environment.NewLine, real);
        var sample = StatusCommand.FormatLines(SampleStatusJson(now), now, options) ?? [];
        return string.Join(Environment.NewLine, sample);
    }

    private static string? ReadStatusFile()
    {
        try
        {
            return File.ReadAllText(StatusFileWriter.PathIn(AppPaths.DataDirectory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>A status document with every provider at made-up numbers, for a preview before any read.</summary>
    internal static string SampleStatusJson(DateTimeOffset now)
    {
        var entries = ProviderRegistry.Kinds.Select((kind, i) => new StatusEntry(
            kind.Id, kind.DisplayName, null, ProviderStatus.Ok,
            [
                new UsageWindow("5h", WindowKind.FiveHour, Math.Max(5, 42 - i * 10), now.AddMinutes(134 + i * 40), 300),
                new UsageWindow("week", WindowKind.Weekly, Math.Max(5, 63 - i * 12), now.AddHours(76 + i * 20), 10080),
            ]));
        return StatusFileWriter.BuildJson(entries, now);
    }

    /// <summary>The options the copy button puts on the command.</summary>
    internal StatusLineOptions StatusLineOptions => BuildStatusLineOptions(_settings);

    internal static StatusLineOptions BuildStatusLineOptions(AppSettings settings)
    {
        var shown = settings.StatusLineProviders.Where(AppSettings.KnownProviderIds.Contains).ToList();
        return new StatusLineOptions
        {
            // Every provider ticked is the same as none named: a provider added later then shows too.
            Providers = shown.Count == AppSettings.KnownProviderIds.Count ? [] : shown,
            Hidden = [.. settings.StatusLineHidden.Where(StatusLineOptions.Parts.Contains)],
            OneLine = settings.StatusLineOneLine,
        };
    }

    private ObservableCollection<StatusLineToggle> BuildStatusLineProviders() =>
    [
        .. ProviderRegistry.Kinds.Select(kind => new StatusLineToggle(kind.Id, kind.DisplayName, null,
            IsStatusLineProviderOn(kind.Id), SaveStatusLineProviders)),
    ];

    private ObservableCollection<StatusLineToggle> BuildStatusLineParts() =>
    [
        .. StatusLinePartLabels.Select(part => new StatusLineToggle(part.Part, LocalizationService.Instance[part.LabelKey], part.LabelKey,
            !_settings.StatusLineHidden.Contains(part.Part), SaveStatusLineParts)),
    ];

    private bool IsStatusLineProviderOn(string id) =>
        _settings.StatusLineProviders.Count == 0 || _settings.StatusLineProviders.Contains(id);

    private void SaveStatusLineProviders()
    {
        var on = StatusLineProviderToggles.Where(t => t.IsOn).Select(t => t.Key).ToList();
        if (on.Count == 0)
        {
            // A line without any provider shows nothing: the last one stays ticked.
            RefreshStatusLineToggles();
            return;
        }
        // All ticked is stored as "all", so a provider added in a later version is shown too.
        _settings.StatusLineProviders = on.Count == StatusLineProviderToggles.Count ? [] : on;
        OnPropertyChanged(nameof(StatusLinePreview));
        _store.RequestSave(_settings);
    }

    private void SaveStatusLineParts()
    {
        _settings.StatusLineHidden = [.. StatusLinePartToggles.Where(t => !t.IsOn).Select(t => t.Key)];
        OnPropertyChanged(nameof(StatusLinePreview));
        _store.RequestSave(_settings);
    }

    /// <summary>Moves every switch to the stored values (after a reset or a restored backup) and
    /// relabels the parts in the app's language.</summary>
    private void RefreshStatusLineToggles()
    {
        foreach (var toggle in StatusLineProviderToggles)
            toggle.Set(IsStatusLineProviderOn(toggle.Key));
        foreach (var toggle in StatusLinePartToggles)
        {
            toggle.Set(!_settings.StatusLineHidden.Contains(toggle.Key));
            toggle.RefreshLabel();
        }
        OnPropertyChanged(nameof(StatusLineOneLine));
        OnPropertyChanged(nameof(StatusLinePreview));
    }
}
