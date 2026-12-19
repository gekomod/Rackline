using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rackline.Mobile.ViewModels;

/// <summary>One segment of a segmented control (SegmentTemplate in App.xaml).</summary>
public sealed partial class SegmentItem(string key, string title, string count, Action<SegmentItem> select) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public string Count { get; } = count;
    [ObservableProperty] private bool _selected;

    [RelayCommand]
    private void Select() => select(this);

    /// <summary>Marks <paramref name="key"/> as the selected one.</summary>
    public static void Mark(IEnumerable<SegmentItem> items, string key)
    {
        foreach (var i in items) i.Selected = i.Key == key;
    }
}
