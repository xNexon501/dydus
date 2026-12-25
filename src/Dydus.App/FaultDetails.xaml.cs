using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One thing that went wrong, in the unfolded part of a message.</summary>
/// <param name="Name">Who or what it is about. Empty when the message above says it.</param>
/// <param name="Why">The likely reason and what helps. Empty when the message above says it.</param>
/// <param name="Technical">The exact error, in English.</param>
public sealed record FaultRow(string Name, string Why, string Technical);

/// <summary>
/// An error as the user reads it. WHY never only "something went wrong": who reads it has to be able to do something, or to look it up.
/// </summary>
/// <param name="Title">What did not work.</param>
/// <param name="Why">The likely reason and what helps. Empty when the title says it all.</param>
/// <param name="Technical">The exact error. Empty when there is none, then nothing unfolds.</param>
internal sealed record Fault(string Title, string Why = "", string Technical = "")
{
    /// <param name="what">The key of the text that says what did not work.</param>
    public static Fault Of(string what, Exception? error) => error is null
        ? new(Strings.Get(what))
        : new(Strings.Get(what), Because(ErrorCauses.Of(error)), ErrorDetails.Of(error));

    /// <summary>For an error of which only the text is left.</summary>
    public static Fault Of(string what, string? technical) => string.IsNullOrWhiteSpace(technical)
        ? new(Strings.Get(what))
        : new(Strings.Get(what), Because(ErrorCause.Unknown), technical);

    public static string Because(ErrorCause cause) => Strings.Get($"Cause_{cause}");

    public Fault With(string hint) => this with { Why = $"{Why} {hint}" };

    /// <summary>In one sentence, for places without room for the rest.</summary>
    public string Short => Why.Length > 0 ? $"{Title} {Why}" : Title;

    public void ShowIn(InfoBar bar, FaultDetails details, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        bar.Severity = severity;
        bar.Title = Title;
        bar.Message = Why;
        details.ShowIn(bar, Title, Technical.Length > 0 ? [new FaultRow("", "", Technical)] : []);
        bar.IsOpen = true;
    }
}

/// <summary>The part of a message that unfolds: see <see cref="Fault"/>.</summary>
public sealed partial class FaultDetails : UserControl
{
    private Button? _button;
    private string _what = "";
    private IReadOnlyList<FaultRow> _rows = [];

    public FaultDetails() => InitializeComponent();

    /// <summary>What did not work, for a row of a list. Set before <see cref="Faults"/>.</summary>
    public string What { get; set; } = "";

    /// <summary>For a row of a list, in place of <see cref="Show"/>.</summary>
    public IReadOnlyList<FaultRow> Faults
    {
        get => _rows;
        set => Show(What, value);
    }

    /// <param name="what">What did not work: the first line of what is copied.</param>
    /// <param name="rows">None hides the link too.</param>
    internal void Show(string what, IReadOnlyList<FaultRow> rows)
    {
        // WHY left open for the same: a background round shows the results anew while the user reads.
        if (what == _what && rows.SequenceEqual(_rows))
        {
            return;
        }

        (_what, _rows) = (what, rows);
        Rows.ItemsSource = rows;
        CopyButton.Content = Strings.Get("Fault_Copy");
        Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Toggle.Visibility = Visibility;
        Unfold(false);
    }

    /// <summary>As <see cref="Show"/>, with the button that unfolds it in the line of <paramref name="bar"/> when it has no other one.</summary>
    internal void ShowIn(InfoBar bar, string what, IReadOnlyList<FaultRow> rows)
    {
        if (bar.ActionButton is null)
        {
            _button = new Button();
            _button.Click += OnToggleClick;
            bar.ActionButton = _button;
        }

        Show(what, rows);
    }

    internal void Clear() => Show("", []);

    private Button Toggle => _button ?? OwnButton;

    private void Unfold(bool open)
    {
        Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Toggle.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = Strings.Get("Fault_Details") },
                new FontIcon { Glyph = open ? "\uE70E" : "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        AutomationProperties.SetName(Toggle, Strings.Get("Fault_Details"));
    }

    private void OnToggleClick(object sender, RoutedEventArgs e) => Unfold(Body.Visibility != Visibility.Visible);

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string technical = string.Join("\n", _rows.Select(r => r.Name.Length > 0 ? $"{r.Name}: {r.Technical}" : r.Technical));
        CopyButton.Content = Strings.Get(ClipboardText.TryCopy(ErrorDetails.ForClipboard(SystemInfoReader.Read(), _what, technical)) is null ? "Fault_Copied" : "Fault_NotCopied");
    }
}
