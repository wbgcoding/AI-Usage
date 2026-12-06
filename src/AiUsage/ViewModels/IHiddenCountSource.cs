using System.ComponentModel;

namespace AiUsage.ViewModels;

/// <summary>What the title bar's eye button needs from the main view model: how many providers are
/// hidden right now, and a change notification when that count moves.</summary>
public interface IHiddenCountSource : INotifyPropertyChanged
{
    int HiddenCount { get; }
}
