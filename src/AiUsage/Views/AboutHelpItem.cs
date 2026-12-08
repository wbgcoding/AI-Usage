using System.ComponentModel;
using AiUsage.Services;

namespace AiUsage.Views;

/// <summary>One row of the help list in the About section: the entry's texts and whether it is open.</summary>
internal sealed class AboutHelpItem(HelpEntry entry, bool expanded) : INotifyPropertyChanged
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
