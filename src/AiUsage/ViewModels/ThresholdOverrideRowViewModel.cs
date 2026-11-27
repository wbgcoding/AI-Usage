using System.Collections.ObjectModel;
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
    private readonly Action<ThresholdOverrideRowViewModel> _changed;

    private readonly IReadOnlyList<Choice<string>> _allAgents;

    private readonly IReadOnlyList<Choice<OverrideWindow>> _allWindows;

    /// <summary>The agents this row's list offers: every account that still has a window without an own
    /// row, plus this row's own agent (see <see cref="OfferOnly"/>). Shares the choices of all rows.</summary>
    public ObservableCollection<Choice<string>> Agents { get; }

    /// <summary>The windows this row's list offers: those its agent has no other row for, plus this
    /// row's own window.</summary>
    public ObservableCollection<Choice<OverrideWindow>> Windows { get; }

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
        bool notificationsEnabled, bool notifyOnResetEnabled, Action<ThresholdOverrideRowViewModel> changed,
        Action<ThresholdOverrideRowViewModel> remove)
    {
        _changed = changed;
        _allAgents = agents;
        _allWindows =
        [
            new Choice<OverrideWindow>("Window.FiveHour", OverrideWindow.FiveHour),
            new Choice<OverrideWindow>("Window.Weekly", OverrideWindow.Weekly),
            new Choice<OverrideWindow>("Settings.Threshold.OtherWindows", OverrideWindow.Other),
            new Choice<OverrideWindow>("Settings.Threshold.AllWindows", OverrideWindow.AllWindows),
        ];
        Agents = new(_allAgents);
        Windows = new(_allWindows);
        // Backing fields, not the properties: filling the row from the settings must not store them again.
        this.selectedAgent = FindAgent(agents, agentId);
        this.selectedWindow = _allWindows[(int)window];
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

    /// <summary>Narrows the two lists to what this row may still pick. The row's own agent and window
    /// always stay, so a list never loses the entry it shows.</summary>
    /// <param name="agentOffered">Whether an agent other than the row's own has a window left.</param>
    /// <param name="windowOffered">Whether the row's agent has no other row for a window.</param>
    public void OfferOnly(Func<string, bool> agentOffered, Func<OverrideWindow, bool> windowOffered)
    {
        ShowInPlace(Agents, _allAgents.Where(agent => agent == SelectedAgent || agentOffered(agent.Value)).ToList());
        ShowInPlace(Windows, _allWindows.Where(window => window == SelectedWindow || windowOffered(window.Value)).ToList());
    }

    /// <summary>Points the row at another window, adding it to the window list first so the list's
    /// selection never refers to an entry it does not hold.</summary>
    public void SelectWindow(OverrideWindow window)
    {
        var choice = _allWindows[(int)window];
        ShowInPlace(Windows, _allWindows.Where(entry => entry == choice || Windows.Contains(entry)).ToList());
        SelectedWindow = choice;
    }

    // Removes and inserts single entries instead of refilling the list, so a list on screen keeps its
    // selection. "wanted" is always in the full list's order.
    private static void ShowInPlace<T>(ObservableCollection<T> shown, IReadOnlyList<T> wanted)
    {
        for (var i = shown.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(shown[i]))
                shown.RemoveAt(i);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i >= shown.Count || !EqualityComparer<T>.Default.Equals(shown[i], wanted[i]))
                shown.Insert(i, wanted[i]);
        }
    }

    /// <summary>Re-resolves the window names and the screen-reader texts after a language switch.</summary>
    public void RefreshLabels()
    {
        foreach (var choice in _allWindows)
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
        _changed(this);
    }

    partial void OnSelectedWindowChanged(Choice<OverrideWindow>? value)
    {
        OnPropertyChanged(nameof(Window));
        RefreshAgentName();
        _changed(this);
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

        _changed(this);
    }

    partial void OnEnabledChanged(bool value) => _changed(this);

    partial void OnNotificationsEnabledChanged(bool value) => _changed(this);

    partial void OnNotifyOnResetEnabledChanged(bool value) => _changed(this);
}
