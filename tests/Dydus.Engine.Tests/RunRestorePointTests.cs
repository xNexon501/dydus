using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>
/// The restore point step decides whether a run may install without a restore point, so every path through it is
/// pinned here: no point and no consent must never end in an install.
/// </summary>
public class RunRestorePointTests
{
    private static readonly RestorePointHandle _created = new(101, CreatedHere: true);
    private static readonly RestorePointHandle _reused = new(100, CreatedHere: false);

    /// <summary>Fake System Restore: answers Begin from a queue (the last answer repeats) and records every call.</summary>
    private sealed class FakeRestore
    {
        private readonly Queue<(RestorePointResult, RestorePointHandle?, string?)> _answers;
        private (RestorePointResult, RestorePointHandle?, string?) _last;

        public FakeRestore(params (RestorePointResult, RestorePointHandle?, string?)[] answers)
        {
            _answers = new(answers);
            _last = answers[^1];
        }

        public List<string> BeginNames { get; } = [];

        public int EnableCalls { get; private set; }

        public string? EnableError { get; init; }

        public List<RestorePointHandle> Ended { get; } = [];

        public bool EndSucceeds { get; init; } = true;

        public RestorePointCalls Calls => new(
            name =>
            {
                BeginNames.Add(name);
                return _answers.Count > 0 ? _last = _answers.Dequeue() : _last;
            },
            () =>
            {
                EnableCalls++;
                return EnableError;
            },
            handle =>
            {
                Ended.Add(handle);
                return EndSucceeds;
            },
            TimeSpan.Zero);
    }

    /// <summary>Collects events synchronously (<see cref="Progress{T}"/> would post them to the thread pool).</summary>
    private sealed class Events : IProgress<UpdateEvent>
    {
        public List<UpdateEvent> All { get; } = [];

        public void Report(UpdateEvent value)
        {
            lock (All)
            {
                All.Add(value);
            }
        }

        public Type[] Types => [.. All.Select(e => e.GetType())];
    }

    private static UpdateOptions Asking(RestorePointChoice choice, List<bool>? asked = null) => new(
        AskWhenRestoreOff: (byPolicy, _) =>
        {
            asked?.Add(byPolicy);
            return Task.FromResult(choice);
        });

    private static Task<RestorePointStep> Begin(FakeRestore restore, UpdateOptions options, Events? events = null, Task? firstVerified = null) =>
        RunRestorePoint.BeginAsync(restore.Calls, options, "driver updates", firstVerified ?? Task.CompletedTask, events, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Skip_NeverCallsSystemRestore()
    {
        var restore = new FakeRestore((RestorePointResult.Created, _created, null));
        var events = new Events();

        var step = await Begin(restore, new UpdateOptions(SkipRestorePoint: true), events);

        Assert.Equal(new RestorePointStep(null), step);
        Assert.Empty(restore.BeginNames);
        Assert.Empty(events.All);
    }

    [Fact]
    public async Task Created_ReturnsTheHandle_NamedAfterTheProduct()
    {
        var restore = new FakeRestore((RestorePointResult.Created, _created, null));
        var events = new Events();

        var step = await Begin(restore, new UpdateOptions(), events);

        Assert.Same(_created, step.Handle);
        Assert.Null(step.Stop);
        Assert.Equal(["DYDUŚ: driver updates"], restore.BeginNames);
        Assert.Equal([typeof(RestorePointStarted), typeof(RestorePointReady)], events.Types);
    }

    [Fact]
    public async Task Reused_GoesOnWithTheExistingPoint()
    {
        var restore = new FakeRestore((RestorePointResult.Reused, _reused, null));
        var events = new Events();

        var step = await Begin(restore, new UpdateOptions(), events);

        Assert.Same(_reused, step.Handle);
        Assert.Null(step.Stop);
        Assert.Equal(_reused, Assert.IsType<RestorePointReused>(events.All[^1]).Point);
    }

    [Fact]
    public async Task Failed_StopsWithTheError()
    {
        var restore = new FakeRestore((RestorePointResult.Failed, null, "srclient failed"));

        var step = await Begin(restore, Asking(RestorePointChoice.ContinueWithout));

        Assert.Equal(new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Failed, "srclient failed"), step);
    }

    [Theory]
    [InlineData(RestorePointResult.Disabled)]
    [InlineData(RestorePointResult.DisabledByPolicy)]
    public async Task Off_NobodyToAsk_StopsWithoutInstalling(RestorePointResult off)
    {
        var restore = new FakeRestore((off, null, "off"));

        var step = await Begin(restore, new UpdateOptions());

        Assert.Equal(UpdateStop.NoRestorePoint, step.Stop);
        Assert.Equal(off, step.Result);
        Assert.Null(step.Handle);
    }

    [Fact]
    public async Task Off_ContinueWithout_GoesOnWithoutAPoint()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null));
        var events = new Events();
        var asked = new List<bool>();

        var step = await Begin(restore, Asking(RestorePointChoice.ContinueWithout, asked), events);

        Assert.Equal(new RestorePointStep(null), step);
        Assert.Equal([false], asked);
        Assert.Equal(0, restore.EnableCalls);
        Assert.Equal([typeof(RestorePointStarted), typeof(RestorePointOff), typeof(RestorePointAsked), typeof(RestorePointSkipped)], events.Types);
    }

    [Fact]
    public async Task Off_AsksOnlyOnceAPackageIsVerified()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null));
        var asked = new List<bool>();
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = Begin(restore, Asking(RestorePointChoice.ContinueWithout, asked), firstVerified: verified.Task);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.False(running.IsCompleted);
        Assert.Empty(asked);

        verified.SetResult();
        var step = await running;

        Assert.Single(asked);
        Assert.Null(step.Stop);
    }

    [Fact]
    public async Task Off_RunEndsBeforeAnythingIsVerified_CancelledWithoutAsking()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null));
        var asked = new List<bool>();
        using var stop = new CancellationTokenSource();
        var never = new TaskCompletionSource().Task;

        var running = RunRestorePoint.BeginAsync(restore.Calls, Asking(RestorePointChoice.TurnOn, asked), "driver updates", never, null, stop.Token);
        await stop.CancelAsync();
        var step = await running;

        Assert.Equal(UpdateStop.Cancelled, step.Stop);
        Assert.Empty(asked);
        Assert.Equal(0, restore.EnableCalls);
    }

    [Fact]
    public async Task Off_Cancel_Cancelled()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null));

        var step = await Begin(restore, Asking(RestorePointChoice.Cancel));

        Assert.Equal(new RestorePointStep(null, UpdateStop.Cancelled), step);
        Assert.Equal(0, restore.EnableCalls);
    }

    [Fact]
    public async Task Off_QuestionThrows_NoRestorePointWithTheReason()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null));
        var options = new UpdateOptions(AskWhenRestoreOff: (_, _) => throw new InvalidOperationException("no window"));

        var step = await Begin(restore, options);

        Assert.Equal(UpdateStop.NoRestorePoint, step.Stop);
        Assert.Equal(RestorePointResult.Disabled, step.Result);
        Assert.Equal("the question could not be shown: no window", step.Error);
    }

    [Fact]
    public async Task Off_TurnOn_TurnsItOnAndCreatesThePoint()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null), (RestorePointResult.Created, _created, null));
        var events = new Events();

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn), events);

        Assert.Same(_created, step.Handle);
        Assert.Null(step.Stop);
        Assert.Equal(1, restore.EnableCalls);
        Assert.Equal(2, restore.BeginNames.Count);
        Assert.Equal(
            [typeof(RestorePointStarted), typeof(RestorePointOff), typeof(RestorePointAsked), typeof(RestorePointTurningOn), typeof(RestorePointReady)],
            events.Types);
    }

    [Fact]
    public async Task Off_TurnOn_RetriesWhileProtectionComesUp()
    {
        var restore = new FakeRestore(
            (RestorePointResult.Disabled, null, null),
            (RestorePointResult.Disabled, null, null),
            (RestorePointResult.Disabled, null, null),
            (RestorePointResult.Created, _created, null));

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn));

        Assert.Same(_created, step.Handle);
        Assert.Equal(4, restore.BeginNames.Count);
    }

    [Fact]
    public async Task Off_TurnOn_StillOffAfterTheRetries_NoRestorePoint()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, "still off"));

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn));

        Assert.Equal(new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Disabled, "still off"), step);
        Assert.Equal(1 + 1 + RunRestorePoint.RetriesAfterTurningOn, restore.BeginNames.Count);
    }

    [Fact]
    public async Task Off_TurnOn_OtherErrorAfterTurningOn_NoRetry()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null), (RestorePointResult.Failed, null, "disk full"));

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn));

        Assert.Equal(new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Failed, "disk full"), step);
        Assert.Equal(2, restore.BeginNames.Count);
    }

    [Fact]
    public async Task Off_TurningOnFails_NoRestorePointWithTheError()
    {
        var restore = new FakeRestore((RestorePointResult.Disabled, null, null)) { EnableError = "access denied" };

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn));

        Assert.Equal(new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Failed, "access denied"), step);
        Assert.Single(restore.BeginNames);
    }

    [Fact]
    public async Task OffByPolicy_TurnOnCountsAsCancel_NeverTurnsItOn()
    {
        var restore = new FakeRestore((RestorePointResult.DisabledByPolicy, null, null));
        var asked = new List<bool>();

        var step = await Begin(restore, Asking(RestorePointChoice.TurnOn, asked));

        Assert.Equal(new RestorePointStep(null, UpdateStop.Cancelled), step);
        Assert.Equal([true], asked);
        Assert.Equal(0, restore.EnableCalls);
    }

    [Fact]
    public async Task OffByPolicy_ContinueWithout_GoesOn()
    {
        var restore = new FakeRestore((RestorePointResult.DisabledByPolicy, null, null));

        var step = await Begin(restore, Asking(RestorePointChoice.ContinueWithout));

        Assert.Equal(new RestorePointStep(null), step);
    }

    [Fact]
    public async Task End_ClosesOnlyAPointCreatedHere()
    {
        var restore = new FakeRestore((RestorePointResult.Created, _created, null));

        Assert.True(await RunRestorePoint.EndAsync(restore.Calls, Task.FromResult(new RestorePointStep(_created))));
        Assert.True(await RunRestorePoint.EndAsync(restore.Calls, Task.FromResult(new RestorePointStep(_reused))));
        Assert.True(await RunRestorePoint.EndAsync(restore.Calls, Task.FromResult(new RestorePointStep(null, UpdateStop.Cancelled))));

        Assert.Equal([_created], restore.Ended);
    }

    [Fact]
    public async Task End_ClosingFails_False()
    {
        var restore = new FakeRestore((RestorePointResult.Created, _created, null)) { EndSucceeds = false };

        Assert.False(await RunRestorePoint.EndAsync(restore.Calls, Task.FromResult(new RestorePointStep(_created))));
    }

    [Fact]
    public async Task End_FailedOrCancelledStep_NothingToClose()
    {
        var restore = new FakeRestore((RestorePointResult.Created, _created, null));

        Assert.True(await RunRestorePoint.EndAsync(restore.Calls, Task.FromException<RestorePointStep>(new InvalidOperationException())));
        Assert.True(await RunRestorePoint.EndAsync(restore.Calls, Task.FromCanceled<RestorePointStep>(new CancellationToken(true))));
        Assert.Empty(restore.Ended);
    }
}
