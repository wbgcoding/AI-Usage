using AiUsage.Models;
using AiUsage.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>What one own-threshold row is about: one window kind of the agent, or all of its windows
/// at once (then the row carries the agent's two notification switches instead of a threshold).</summary>
public enum OverrideWindow
{
    FiveHour,
    Weekly,
    Other,
    AllWindows,
}

/// <summary>One line of the "Own thresholds" list: an agent, a window, and either an own threshold for
/// that window or - for the "All windows" choice - that agent's "Notifications" and "Notify on reset"
/// switches. The row only holds the values; <see cref="SettingsViewModel"/> turns the whole list into
/// the stored settings whenever one of them changes.</summary>
public sealed partial class ThresholdOverrideRowViewModel : ObservableObject
{
    private readonly Action _changed;

    /// <summary>Every agent the agent list offers, shared by all rows.</summary>
    public IReadOnlyList<Choice<string>> Agents { get; }

    public IReadOnlyList<Choice<OverrideWindow>> Windows { get; }

    [ObservableProperty]
    private Choice<string>? selectedAgent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllWindows))]
    [NotifyPropertyChangedFor(nameof(IsSingleWindow))]
    private Choice<OverrideWindow>? selectedWindow;

    [ObservableProperty]
    private bool enabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PercentLabel))]
    [NotifyPropertyChangedFor(nameof(PercentFullLabel))]
    private double percent;

    [ObservableProperty]
    private bool notificationsEnabled;

    [ObservableProperty]
    private bool notifyOnResetEnabled;

    /// <summary>True while another row already holds this agent and window: this one is shown with a
    /// notice and not stored.</summary>
    [ObservableProperty]
    private bool isDuplicate;

    public string AgentId => SelectedAgent?.Value ?? "";

    public OverrideWindow Window => SelectedWindow?.Value ?? OverrideWindow.FiveHour;

    public bool IsAllWindows => Window == OverrideWindow.AllWindows;

    public bool IsSingleWindow => !IsAllWindows;

    public string PercentLabel => StatusTextMap.FormatUsagePercent(Percent);

    public string AgentName => SelectedAgent?.Label ?? "";

    /// <summary>Names the slider for a screen reader, which otherwise reads a bare number.</summary>
    public string PercentFullLabel => Loc.Format("Format.LabelValue", TextCompose.NameAndItem(AgentName, SelectedWindow?.Label ?? ""), PercentLabel);

    /// <summary>Names what the row's on/off box toggles, including whose row it is.</summary>
    public string EnabledFullLabel => Loc.Format("Format.LabelValue", TextCompose.NameAndItem(AgentName, SelectedWindow?.Label ?? ""), Loc["Settings.On"]);

    public string NotificationsFullLabel => Loc.Format("Format.LabelValue", TextCompose.NameAndItem(AgentName, Loc["Settings.Threshold.Notifications"]), Loc["Settings.On"]);

    public string NotifyOnResetFullLabel => Loc.Format("Format.LabelValue", TextCompose.NameAndItem(AgentName, Loc["Settings.Threshold.NotifyOnReset"]), Loc["Settings.On"]);

    public string RemoveFullLabel => TextCompose.NameAndItem(AgentName, Loc["Settings.Threshold.Remove"]);

    public IRelayCommand RemoveCommand { get; }

    private static LocalizationService Loc => LocalizationService.Instance;

    public ThresholdOverrideRowViewModel(
        IReadOnlyList<Choice<string>> agents, string agentId, OverrideWindow window, double percent, bool enabled,
        bool notificationsEnabled, bool notifyOnResetEnabled, Action changed, Action<ThresholdOverrideRowViewModel> remove)
    {
        _changed = changed;
        Agents = agents;
        Windows =
        [
            new Choice<OverrideWindow>("Window.FiveHour", OverrideWindow.FiveHour),
            new Choice<OverrideWindow>("Window.Weekly", OverrideWindow.Weekly),
            new Choice<OverrideWindow>("Settings.Threshold.OtherWindows", OverrideWindow.Other),
            new Choice<OverrideWindow>("Settings.Threshold.AllWindows", OverrideWindow.AllWindows),
        ];
        // Backing fields, not the properties: filling the row from the settings must not store them again.
        this.selectedAgent = FindAgent(agents, agentId);
        this.selectedWindow = Windows[(int)window];
        this.percent = SettingsRanges.ClampThreshold(percent);
        this.enabled = enabled;
        this.notificationsEnabled = notificationsEnabled;
        this.notifyOnResetEnabled = notifyOnResetEnabled;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    private static Choice<string>? FindAgent(IReadOnlyList<Choice<string>> agents, string agentId)
    {
        foreach (var agent in agents)
        {
            if (agent.Value == agentId)
                return agent;
        }

        return agents.Count > 0 ? agents[0] : null;
    }

    /// <summary>Re-resolves the window names and the screen-reader texts after a language switch.</summary>
    public void RefreshLabels()
    {
        foreach (var choice in Windows)
            choice.RefreshLabel();
        OnPropertyChanged(nameof(PercentLabel));
        RefreshAgentName();
    }

    /// <summary>An account's name can arrive after this row was built.</summary>
    public void RefreshAgentName()
    {
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(PercentFullLabel));
        OnPropertyChanged(nameof(EnabledFullLabel));
        OnPropertyChanged(nameof(NotificationsFullLabel));
        OnPropertyChanged(nameof(NotifyOnResetFullLabel));
        OnPropertyChanged(nameof(RemoveFullLabel));
    }

    /// <summary>The screen-reader name of this row's list item (WPF otherwise reads the type name).</summary>
    public override string ToString() => TextCompose.NameAndItem(AgentName, SelectedWindow?.Label ?? "");

    partial void OnSelectedAgentChanged(Choice<string>? value)
    {
        OnPropertyChanged(nameof(AgentId));
        RefreshAgentName();
        _changed();
    }

    partial void OnSelectedWindowChanged(Choice<OverrideWindow>? value)
    {
        OnPropertyChanged(nameof(Window));
        RefreshAgentName();
        _changed();
    }

    // A value outside the range is put back clamped, which runs this again with the clamped value.
    partial void OnPercentChanged(double value)
    {
        var clamped = SettingsRanges.ClampThreshold(value);
        if (Math.Abs(clamped - value) > 0.001)
        {
            Percent = clamped;
            return;
        }

        _changed();
    }

    partial void OnEnabledChanged(bool value) => _changed();

    partial void OnNotificationsEnabledChanged(bool value) => _changed();

    partial void OnNotifyOnResetEnabledChanged(bool value) => _changed();
}
