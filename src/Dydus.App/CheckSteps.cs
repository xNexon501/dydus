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

    /// <summary>Done, but not with everything: the rest comes later.</summary>
    Partly,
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

    /// <summary>Its name in the log, which is English.</summary>
    public required string LogName { get; init; }

    /// <summary>How long it ran; null until it has ended.</summary>
    internal TimeSpan? Took { get; private set; }

    internal TimeSpan Running => TimeSpan.FromMilliseconds(Environment.TickCount64 - StartedAt);

    /// <summary>The line under the title: first what the step is for, then what it does now, then how it ended.</summary>
    public string Detail
    {
        get => _detail;
        set
        {
            if (Set(ref _detail, value))
            {
            }
        }
    }

    /// <summary>Makes the line of a step that can't be measured, from the time it has been running. Null for other steps.</summary>
    internal Func<string, string>? TimedDetail { get; set; }

    internal long StartedAt { get; set; }

    public StepState State
    {
        get => _state;
        set
        {
            if (_state == StepState.Running && value != StepState.Running)
            {
                Took = Running;
            }

            if (Set(ref _state, value))
            {
                OnPropertyChanged(nameof(WaitingVisibility));
                OnPropertyChanged(nameof(RunningVisibility));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(DoneVisibility));
                OnPropertyChanged(nameof(PartlyVisibility));
                OnPropertyChanged(nameof(FailedVisibility));
                OnPropertyChanged(nameof(SkippedVisibility));
                OnPropertyChanged(nameof(BarOpacity));
                OnPropertyChanged(nameof(TitleOpacity));
            }
        }
    }

    public Visibility WaitingVisibility => Is(StepState.Waiting);

    public Visibility RunningVisibility => Is(StepState.Running);

    /// <summary>WHY apart from the visibility: a hidden ProgressRing that stays active keeps animating.</summary>
    public bool IsRunning => _state == StepState.Running;

    public Visibility DoneVisibility => Is(StepState.Done);

    public Visibility PartlyVisibility => Is(StepState.Partly);

    public Visibility FailedVisibility => Is(StepState.Failed);

    public Visibility SkippedVisibility => Is(StepState.Skipped);

    /// <summary>Steps that haven't run (yet) are dimmed, like in a Windows setup wizard.</summary>
    public double TitleOpacity => _state is StepState.Waiting or StepState.Skipped ? 0.6 : 1;

    /// <summary>
    /// A measurable step (catalog devices, a download) shows a bar while it runs. WHY by opacity: the bar keeps its room,
    /// so the steps below don't move when it comes and goes.
    /// </summary>
    public double BarOpacity => _hasBar && _state == StepState.Running ? 1 : 0;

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
            OnPropertyChanged(nameof(BarOpacity));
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

    /// <summary>The check's log: shown live under the steps, and saved as a file.</summary>
    public RunLog RunLog => _log;

    public string LogText => _log.Text;

    /// <summary>A step with its title and, under <c>&lt;key&gt;_What</c>, one sentence on what it is for.</summary>
    public static CheckStep Step(string key, string logName) => new() { Title = Strings.Get(key), LogName = logName, Detail = Strings.Get(key + "_What") };

    /// <summary>Starts <paramref name="step"/>; a step still running before it is done by now (the check moved on).</summary>
    /// <param name="detail">What it does now; null leaves the sentence on what the step is for.</param>
    public void Run(CheckStep step, string? detail = null)
    {
        foreach (var s in Items.TakeWhile(s => s != step).Where(s => s.State == StepState.Running))
        {
            Answered(s);
        }

        Start(step, detail);
    }

    /// <summary>Starts <paramref name="step"/> next to the ones that still run: the sources of a check are asked at the same time.</summary>
    /// <param name="detail">See <see cref="Run"/>.</param>
    public void Start(CheckStep step, string? detail = null)
    {
        if (detail is not null)
        {
            step.Detail = detail;
        }

        step.StartedAt = Environment.TickCount64;
        step.State = StepState.Running;
        Tick();
    }

    /// <summary>Once a second: the time of a step that can't be measured, so the user sees that it goes on.</summary>
    public void Tick()
    {
        foreach (var s in Items.Where(s => s is { State: StepState.Running, TimedDetail: not null }))
        {
            s.Detail = s.TimedDetail!(TimeText(s));
        }
    }

    /// <summary>How long a step has been running, as minutes and seconds.</summary>
    private static string TimeText(CheckStep step) => RunText.Time(step.Running);

    /// <summary>Done; a step that can't be measured says how long it took.</summary>
    public static void Answered(CheckStep step) =>
        Done(step, step.TimedDetail is null ? null : Strings.Format("Step_Answered", TimeText(step)));

    public static void Done(CheckStep step, string? detail = null)
    {
        if (detail is not null)
        {
            step.Detail = detail;
        }

        step.State = StepState.Done;
    }

    /// <summary>Ended without some of what it was to do. WHY not simply done: a green tick says that nothing is missing.</summary>
    public static void Partly(CheckStep step, string detail)
    {
        step.Detail = detail;
        step.State = StepState.Partly;
    }

    /// <summary>WHY no message: it is a technical English one; the log under the steps has it.</summary>
    public static void Fail(CheckStep step)
    {
        step.Detail = Strings.Get("Step_Failed");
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
    }

    /// <summary>Saves the log as a file (the Logs tab); a later save writes the same file again.</summary>
    public void Save(LogResult result, string summary)
    {
        _saved = (result, summary);
        AppLogs.Save(_log, result, summary, Times());
    }

    /// <summary>How long each step took; a cancelled check has some that did not finish.</summary>
    private string? Times()
    {
        var parts = Items
            .Select(s => s.Took is { } took ? $"{s.LogName} {RunLog.Seconds(took)}" : s.State == StepState.Running ? $"{s.LogName} {RunLog.Seconds(s.Running)} (not finished)" : null)
            .OfType<string>()
            .ToList();
        return parts.Count == 0 ? null : $"Partly at the same time: {string.Join(", ", parts)}";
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
