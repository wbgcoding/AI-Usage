using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using AiUsage.Services;

namespace AiUsage.Views;

/// <summary>
/// The in-app help: the questions of <see cref="HelpContent"/> as a list of expanders, in the app's
/// language (German or English). Entirely local, no network: the footer button is the only way out,
/// to the project page.
/// </summary>
public partial class HelpWindow : Window
{
    private static HelpWindow? s_open;

    private readonly ObservableCollection<HelpItem> _items = [];

    /// <param name="openEntryId">The entry to expand at first, or null for all collapsed.</param>
    public HelpWindow(string? openEntryId = null)
    {
        InitializeComponent();
        WindowChromeNative.Bootstrap(this);
        TitleBarControl.TitleText = LocalizationService.Instance["Help.Title"];
        EntryList.ItemsSource = _items;
        Fill(openEntryId is null ? new HashSet<string>() : [openEntryId]);

        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
        Closed += (_, _) => LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
        PreviewKeyDown += (_, e) => { if (EscapeKey.ClosesWindow(e)) Close(); };
        Loaded += (_, _) => LimitHeightToScreen();
    }

    /// <summary>Shows the help owned by <paramref name="owner"/>; a help window that is already open
    /// is brought forward and, when an entry is named, opens that one.</summary>
    public static void ShowFor(Window? owner, string? openEntryId = null)
    {
        if (s_open is { } open)
        {
            open.Expand(openEntryId);
            open.Activate();
            return;
        }

        var window = new HelpWindow(openEntryId);
        s_open = window;
        window.Closed += (_, _) => s_open = null;
        OwnerWindowResolver.ApplyOwner(window, owner);
        window.Show();
    }

    /// <summary>The entry ids that are expanded right now, for a test.</summary>
    internal IReadOnlyList<string> ExpandedIds => _items.Where(i => i.IsExpanded).Select(i => i.Id).ToList();

    internal int EntryCount => _items.Count;

    private void Fill(HashSet<string> openIds)
    {
        _items.Clear();
        foreach (var entry in HelpContent.ForActiveLanguage())
            _items.Add(new HelpItem(entry, expanded: openIds.Contains(entry.Id)));
    }

    private void Expand(string? entryId)
    {
        if (entryId is null)
            return;
        foreach (var item in _items)
            item.IsExpanded = item.Id == entryId;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLanguageChanged(sender, e));
            return;
        }

        TitleBarControl.TitleText = LocalizationService.Instance["Help.Title"];
        Fill(_items.Where(i => i.IsExpanded).Select(i => i.Id).ToHashSet());
    }

    /// <summary>With the whole list open on a small screen the window stops at the work area and the
    /// list scrolls, so the footer button stays reachable.</summary>
    private void LimitHeightToScreen() => MaxHeight = SystemParameters.WorkArea.Height;

    private void MoreOnline_Click(object sender, RoutedEventArgs e) => ShellOpen.TryOpen(AppInfo.HelpUrl);

    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => Close();

    /// <summary>One row of the list: the entry's texts and whether it is open.</summary>
    private sealed class HelpItem(HelpEntry entry, bool expanded) : INotifyPropertyChanged
    {
        private bool _isExpanded = expanded;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id => entry.Id;
        public string Question => entry.Question;
        public string Answer => entry.Answer;

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value)
                    return;
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }
    }
}
