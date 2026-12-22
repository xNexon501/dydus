using Dydus.Core;
using Dydus.Windows;

namespace Dydus.Engine;

/// <param name="Stop">Set when the run must not install anything.</param>
internal sealed record RestorePointStep(RestorePointHandle? Handle, UpdateStop? Stop = null, RestorePointResult? Result = null, string? Error = null);

/// <summary>
/// The System Restore calls the step makes. WHY not called directly: the step decides whether anything may be installed
/// without a restore point, and these let its tests run without Windows.
/// </summary>
/// <param name="RetryDelay">Wait between attempts after turning System Restore on.</param>
internal sealed record RestorePointCalls(
    Func<string, (RestorePointResult Result, RestorePointHandle? Handle, string? Error)> Begin,
    Func<string?> EnableOnSystemDrive,
    Func<RestorePointHandle, bool> End,
    TimeSpan RetryDelay)
{
    public static readonly RestorePointCalls Windows = new(RestorePoint.Begin, RestorePoint.EnableOnSystemDrive, RestorePoint.End, TimeSpan.FromSeconds(3));
}

/// <summary>The restore point step of a run, shared by the driver update and the GPU update.</summary>
internal static class RunRestorePoint
{
    /// <summary>WHY retries: turning System Restore on returns before protection is fully on.</summary>
    internal const int RetriesAfterTurningOn = 5;

    /// <summary>
    /// Begins the run's restore point. When System Restore is off, asks the caller; with the user's consent turns it
    /// on and tries again. Never throws for System Restore errors: they end up in the returned step.
    /// </summary>
    /// <param name="description">What the run does, shown in the restore point's name after "DYDUŚ: ".</param>
    /// <param name="firstVerified">Completes when the first package of the run has passed verification.</param>
    public static Task<RestorePointStep> BeginAsync(UpdateOptions options, string description, Task firstVerified, IProgress<UpdateEvent>? progress, CancellationToken ct) =>
        BeginAsync(RestorePointCalls.Windows, options, description, firstVerified, progress, ct);

    internal static async Task<RestorePointStep> BeginAsync(RestorePointCalls calls, UpdateOptions options, string description, Task firstVerified, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        if (options.SkipRestorePoint)
        {
            return new RestorePointStep(null);
        }

        progress?.Report(new RestorePointStarted());
        string name = $"{ProductInfo.Name}: {description}";

        // WHY no cancellation token for Begin: once it has started, the run must learn whether it created a point,
        // so that the point gets closed.
        var (result, handle, error) = await Task.Run(() => calls.Begin(name), CancellationToken.None).ConfigureAwait(false);
        if (result is (RestorePointResult.Disabled or RestorePointResult.DisabledByPolicy) && options.AskWhenRestoreOff is { } ask)
        {
            bool byPolicy = result == RestorePointResult.DisabledByPolicy;
            progress?.Report(new RestorePointOff(byPolicy));
            RestorePointChoice choice;
            try
            {
                // WHY wait for a verified package: a run that ends up installing nothing (every lookup failed) must
                // not ask, and must not turn System Restore on. If none ever verifies, the run's end cancels this.
                await firstVerified.WaitAsync(ct).ConfigureAwait(false);
                progress?.Report(new RestorePointAsked());
                choice = await ask(byPolicy, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new RestorePointStep(null, UpdateStop.Cancelled);
            }
            catch (Exception ex)
            {
                // WHY no throw: the question is the caller's UI code; if it fails, nothing gets installed without a
                // restore point and the run ends normally instead of crashing its caller.
                return new RestorePointStep(null, UpdateStop.NoRestorePoint, result, $"the question could not be shown: {ex.Message}");
            }

            switch (choice)
            {
                case RestorePointChoice.ContinueWithout:
                    progress?.Report(new RestorePointSkipped());
                    return new RestorePointStep(null);
                case RestorePointChoice.TurnOn when !byPolicy:
                    progress?.Report(new RestorePointTurningOn());
                    if (await Task.Run(calls.EnableOnSystemDrive, CancellationToken.None).ConfigureAwait(false) is { } turnOnError)
                    {
                        return new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Failed, turnOnError);
                    }

                    for (int attempt = 0; ; attempt++)
                    {
                        (result, handle, error) = await Task.Run(() => calls.Begin(name), CancellationToken.None).ConfigureAwait(false);
                        if (result != RestorePointResult.Disabled || attempt >= RetriesAfterTurningOn)
                        {
                            break;
                        }

                        try
                        {
                            await Task.Delay(calls.RetryDelay, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return new RestorePointStep(null, UpdateStop.Cancelled);
                        }
                    }

                    break;
                default:
                    return new RestorePointStep(null, UpdateStop.Cancelled);
            }
        }

        switch (result)
        {
            case RestorePointResult.Created:
                progress?.Report(new RestorePointReady(handle!));
                return new RestorePointStep(handle);
            case RestorePointResult.Reused:
                // WHY go on: the reused point is from before this run, so it still undoes these installs.
                progress?.Report(new RestorePointReused(handle!));
                return new RestorePointStep(handle);
            default:
                return new RestorePointStep(null, UpdateStop.NoRestorePoint, result, error);
        }
    }

    /// <summary>
    /// Waits for a step begun by <see cref="BeginAsync"/> (it may have failed or been cancelled) and closes the point
    /// if the run created it. False when closing failed.
    /// </summary>
    public static Task<bool> EndAsync(Task<RestorePointStep> step) => EndAsync(RestorePointCalls.Windows, step);

    internal static async Task<bool> EndAsync(RestorePointCalls calls, Task<RestorePointStep> step)
    {
        await ((Task)step).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !(step.IsCompletedSuccessfully && step.Result.Handle is { CreatedHere: true } point && !calls.End(point));
    }
}
