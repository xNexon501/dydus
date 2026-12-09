using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;

namespace Dydus.App;

public enum StepState
{
    Waiting,
    Running,
    Done,
    Failed,
    Skipped,
}

/// <summary>One step of a check shown while it runs (scan, Windows Update, a catalog...), with its state.</summary>
public sealed partial class CheckStep : INotifyPropertyChanged
{
    private StepState _state;
    private string _detail = "";
    private bool _hasBar;
    private double _value;
    private double _maximum = 1;

    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Title { get; init; }

    public string Detail
    {
        get => _detail;
        set
        {
            if (Set(ref _detail, value))
            {
                OnPropertyChanged(nameof(DetailVisibility));
            }
        }
    }

    public Visibility DetailVisibility => _detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public StepState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                OnPropertyChanged(nameof(WaitingVisibility));
                OnPropertyChanged(nameof(RunningVisibility));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(DoneVisibility));
                OnPropertyChanged(nameof(FailedVisibility));
                OnPropertyChanged(nameof(SkippedVisibility));
                OnPropertyChanged(nameof(BarVisibility));
                OnPropertyChanged(nameof(TitleOpacity));
            }
        }
    }

    public Visibility WaitingVisibility => Is(StepState.Waiting);

    public Visibility RunningVisibility => Is(StepState.Running);

    /// <summary>WHY apart from the visibility: a hidden ProgressRing that stays active keeps animating.</summary>
    public bool IsRunning => _state == StepState.Running;

    public Visibility DoneVisibility => Is(StepState.Done);

    public Visibility FailedVisibility => Is(StepState.Failed);

    public Visibility SkippedVisibility => Is(StepState.Skipped);

    /// <summary>Steps that haven't run (yet) are dimmed, like in a Windows setup wizard.</summary>
    public double TitleOpacity => _state is StepState.Waiting or StepState.Skipped ? 0.6 : 1;

    /// <summary>A measurable step (catalog devices, a download) shows a bar while it runs.</summary>
    public Visibility BarVisibility => _hasBar && _state == StepState.Running ? Visibility.Visible : Visibility.Collapsed;

    public double Value
    {
        get => _value;
        private set => Set(ref _value, value);
    }

    public double Maximum
    {
        get => _maximum;
        private set => Set(ref _maximum, value);
    }

    internal void Progress(double value, double maximum)
    {
        Maximum = Math.Max(maximum, 1);
        Value = Math.Clamp(value, 0, Maximum);
        if (!_hasBar)
        {
            _hasBar = true;
            OnPropertyChanged(nameof(BarVisibility));
        }
    }

    private Visibility Is(StepState state) => _state == state ? Visibility.Visible : Visibility.Collapsed;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The steps of one check and its details log. One instance per check: events of a cancelled check that arrive late
/// go to its own instance, which is no longer shown, so they can't touch the next check's steps.
/// </summary>
internal sealed class CheckSteps
{
    private readonly RunLog _log = new(LogKind.Check, DateTimeOffset.UtcNow);
    private (LogResult Result, string Summary)? _saved;

    public CheckSteps(params CheckStep[] steps)
    {
        Items = [.. steps];
    }

    public ObservableCollection<CheckStep> Items { get; }

    public string LogText => _log.Text;

    /// <summary>Raised on the UI thread after a line was added.</summary>
    public event EventHandler? LogChanged;

    public static CheckStep Step(string titleKey) => new() { Title = Strings.Get(titleKey) };

    /// <summary>Starts <paramref name="step"/>; a step still running before it is done by now (the check moved on).</summary>
    public void Run(CheckStep step, string detail = "")
    {
        foreach (var s in Items.TakeWhile(s => s != step).Where(s => s.State == StepState.Running))
        {
            s.State = StepState.Done;
        }

        step.Detail = detail;
        step.State = StepState.Running;
    }

    public static void Done(CheckStep step, string? detail = null)
    {
        if (detail is not null)
        {
            step.Detail = detail;
        }

        step.State = StepState.Done;
    }

    public static void Fail(CheckStep step, string message)
    {
        step.Detail = message;
        step.State = StepState.Failed;
    }

    /// <summary>The check ended: what still runs is done, what never started was skipped.</summary>
    public void Finish()
    {
        foreach (var s in Items)
        {
            s.State = s.State switch
            {
                StepState.Running => StepState.Done,
                StepState.Waiting => StepState.Skipped,
                _ => s.State,
            };
        }
    }

    /// <summary>Adds a line to the details log. Lines are English, like the CLI's: they are technical diagnostics.</summary>
    public void Log(string line)
    {
        _log.Line(line);
        LogChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Saves the log as a file (the Logs list on the About page); a later save writes the same file again.</summary>
    public void Save(LogResult result, string summary)
    {
        _saved = (result, summary);
        AppLogs.Save(_log, result, summary);
    }

    /// <summary>Saves the lines added since the last <see cref="Save"/>, with its result. Nothing when never saved.</summary>
    public void SaveAgain()
    {
        if (_saved is { } saved)
        {
            AppLogs.Save(_log, saved.Result, saved.Summary);
        }
    }
}
