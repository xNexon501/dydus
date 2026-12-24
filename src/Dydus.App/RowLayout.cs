using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>
/// Whether the lists have room for their columns; one for the whole window. On a narrow one the versions go under the name.
/// WHY not visual states: they belong to a control, and the rows are templates that must all change at once.
/// </summary>
public sealed partial class RowLayout : INotifyPropertyChanged
{
    /// <summary>Below this width of a page the name of a device would have less room than its versions.</summary>
    private const double NarrowWidth = 760;

    private RowLayout()
    {
    }

    public static RowLayout Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsNarrow { get; private set; }

    /// <summary>The width of a column, 0 when the window is too narrow for it or the list has nothing to put in it.</summary>
    public static GridLength Column(bool isNarrow, bool isUsed, double width) => new(!isNarrow && isUsed ? width : 0);

    public static Visibility OnWide(bool isNarrow, bool isUsed) => !isNarrow && isUsed ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility OnNarrow(bool isNarrow, bool isUsed) => isNarrow && isUsed ? Visibility.Visible : Visibility.Collapsed;

    internal void SetWidth(double width)
    {
        bool narrow = width < NarrowWidth;
        if (narrow != IsNarrow)
        {
            IsNarrow = narrow;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNarrow)));
        }
    }
}
