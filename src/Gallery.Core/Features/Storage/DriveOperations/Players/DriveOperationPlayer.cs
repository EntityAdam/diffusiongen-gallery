using System.Runtime.ExceptionServices;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Storage.DriveOperations;

internal sealed record DriveBatchReport(int Played, int Done, string Activity);
internal sealed record DriveFailureSnapshot(ExceptionDispatchInfo CapturedFailureDispatchInfo, Task Task);

/// <summary>A key-holding binding of the queue to one gallery store; disposed when the player stops.</summary>
internal interface IDriveOperationSession : IDisposable
{
    Task<DriveBatchReport> PlayBatchAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Owns one queue-player lifetime. Its readonly lifetime component serializes commands under a gate;
/// each start creates a distinct run owning its cancellation, wake signal and completion count. Queue
/// work remains durable in the catalog. WhenIdleAsync and StopAsync surface run faults; an unobserved
/// fault must be observed before Start can replace the run. An opened session owns one store/key binding
/// until that run releases it, including when the gallery locks.
/// </summary>
internal sealed class DriveOperationPlayer : IDisposable
{
    private readonly Func<IDriveOperationSession?> openSession;
    private readonly Func<Task<DriveQueueCounts>> readCounts;
    private readonly PlayerLifetime playerLifetime = new();

    internal DriveOperationPlayer(Func<IDriveOperationSession?> openSession, Func<Task<DriveQueueCounts>> readCounts)
    {
        this.openSession = openSession;
        this.readCounts = readCounts;
    }

    public event Action? Changed
    {
        add => playerLifetime.AddChanged(value);
        remove => playerLifetime.RemoveChanged(value);
    }

    public DriveQueueStatus Status => playerLifetime.Status;
    public bool IsPaused => playerLifetime.IsPaused;

    public void Start() => playerLifetime.Start(StartRunAsync);

    public Task StartAfterObservingPreviousFailureAsync() => StartAfterCommitAsync(CaptureFailure());

    internal DriveFailureSnapshot? CaptureFailure() => playerLifetime.CaptureFailure();

    internal async Task StartAfterCommitAsync(DriveFailureSnapshot? driveFailureSnapshot)
    {
        if (driveFailureSnapshot is not null)
        {
            try { await driveFailureSnapshot.Task; }
            catch (Exception exception) when (ReferenceEquals(exception, driveFailureSnapshot.CapturedFailureDispatchInfo.SourceException)) { }
            // A different task failure stays available through the normal player fault boundaries.
            catch (Exception) { return; }
        }
        playerLifetime.StartAfterCommit(driveFailureSnapshot?.CapturedFailureDispatchInfo, StartRunAsync);
    }

    private Task StartRunAsync(PlayerRun playerRun) => Task.Run(() => RunAsync(playerRun));

    public async Task PauseAsync()
    {
        var playerRun = playerLifetime.Pause();
        if (playerRun is not null) await ObserveAsync(playerRun);
        await RefreshAsync();
    }

    public void Resume() => playerLifetime.Resume(StartRunAsync);

    public async Task StopAsync()
    {
        var playerRun = playerLifetime.CancelCurrentRun();
        if (playerRun is not null) await ObserveAsync(playerRun);
        playerLifetime.ResetCompletedCount(playerRun);
    }

    internal Task RunWhileStartAdmissionBlockedAsync(Func<Task> action, Func<Task>? afterAction = null) =>
        playerLifetime.RunWhileStartAdmissionBlockedAsync(action, afterAction, ObserveAsync, StartRunAsync, this);

    /// <summary>Includes final refresh and session release; failure is never converted into successful idle.</summary>
    public Task WhenIdleAsync() => WaitForIdleLoopAsync();

    private async Task WaitForIdleLoopAsync()
    {
        while (true)
        {
            var playerRun = playerLifetime.CurrentRun;
            if (playerRun is null) return;
            await ObserveAsync(playerRun);
            if (playerLifetime.IsStoppedCurrent(playerRun)) return;
        }
    }

    public async Task RefreshAsync()
    {
        var publication = playerLifetime.ReadPublicationSnapshot();
        var driveQueueCounts = await readCounts();
        playerLifetime.PublishRefresh(publication, driveQueueCounts);
    }

    public void Dispose() => playerLifetime.Dispose();

    private async Task ObserveAsync(PlayerRun playerRun)
    {
        try { await playerRun.Task; }
        finally
        {
            if (playerRun.Task.IsFaulted) playerLifetime.MarkFaultObserved(playerRun);
        }
    }

    private async Task RunAsync(PlayerRun playerRun)
    {
        try
        {
            while (true)
            {
                playerLifetime.PrepareRunPass(playerRun);
                var driveQueueCounts = await RunBoundSessionAsync(playerRun);
                playerLifetime.PublishIdle(playerRun, driveQueueCounts);
                if (!playerLifetime.TryContinueRun(playerRun, StartRunAsync)) return;
            }
        }
        catch (Exception exception)
        {
            playerLifetime.PublishFault(playerRun, exception);
            throw;
        }
        finally { playerRun.DisposeCancellationTokenSource(); }
    }

    private async Task<DriveQueueCounts> RunBoundSessionAsync(PlayerRun playerRun)
    {
        using var driveOperationSession = openSession();
        if (driveOperationSession is null) return await readCounts();
        while (!playerRun.IsCancellationRequested)
        {
            var task = playerLifetime.PrepareBatchWakeSignalAsync(playerRun);
            var driveBatchReport = await driveOperationSession.PlayBatchAsync(playerRun.Token);
            playerLifetime.RecordBatchOutcome(playerRun, driveBatchReport);
            var driveQueueCounts = await readCounts();
            if (driveBatchReport.Played > 0)
            {
                playerLifetime.PublishBatchOutcome(playerRun, driveBatchReport, driveQueueCounts, DriveQueueState.Running);
                continue;
            }
            if (driveQueueCounts.NextDue is long due)
            {
                playerLifetime.PublishBatchOutcome(playerRun, driveBatchReport, driveQueueCounts,
                    DriveQueueState.Waiting, "Waiting to retry");
                await WaitForRetryDueOrSignalAsync(playerRun, due, task);
                continue;
            }
            if (playerLifetime.ShouldRunAgain(playerRun)) continue;
            return driveQueueCounts;
        }
        return await readCounts();
    }

    private static async Task WaitForRetryDueOrSignalAsync(PlayerRun playerRun, long due, Task task)
    {
        var delay = TimeSpan.FromMilliseconds(Math.Max(10, due - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await Task.WhenAny(Task.Delay(delay, playerRun.Token), task);
    }

    // Run state transitions use PlayerLifetime.Gate; each run owns its token, counters, wake signals and faults.
    private sealed class PlayerRun
    {
        private readonly CancellationTokenSource cancellationTokenSource = new();
        private Task task = Task.CompletedTask;
        private TaskCompletionSource taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool running = true;
        private bool rerunWasRequested;
        private bool shouldRestartAfterCancellation;
        private bool faulted;
        private bool faultObserved;
        private ExceptionDispatchInfo? exceptionDispatchInfo;
        private int completed;

        internal CancellationToken Token => cancellationTokenSource.Token;
        internal Task Task => task;
        internal bool IsCancellationRequested => cancellationTokenSource.IsCancellationRequested;
        internal bool Running => running;
        internal bool RerunWasRequested => rerunWasRequested;
        internal bool ShouldRestartAfterCancellation => shouldRestartAfterCancellation;
        internal bool Faulted => faulted;
        internal bool FaultObserved => faultObserved;
        internal ExceptionDispatchInfo? Failure => exceptionDispatchInfo;
        internal int Completed => completed;

        internal bool TryGetUnobservedFailure(out ExceptionDispatchInfo unobservedFailureDispatchInfo)
        {
            if (!faultObserved && exceptionDispatchInfo is { } capturedFailureDispatchInfo)
            {
                unobservedFailureDispatchInfo = capturedFailureDispatchInfo;
                return true;
            }
            unobservedFailureDispatchInfo = null!;
            return false;
        }

        internal void SetTask(Task value) => task = value;

        internal void DisposeCancellationTokenSource() => cancellationTokenSource.Dispose();

        internal void RequestStart()
        {
            if (cancellationTokenSource.IsCancellationRequested)
                shouldRestartAfterCancellation = true;
            else
                rerunWasRequested = true;
            taskCompletionSource.TrySetResult();
        }

        internal void ResetCompleted() => completed = 0;

        internal void AddCompleted(int count) => completed += count;

        internal void Cancel()
        {
            shouldRestartAfterCancellation = false;
            cancellationTokenSource.Cancel();
            taskCompletionSource.TrySetResult();
        }

        internal void MarkFaultObserved() => faultObserved = true;

        internal void PreparePass() => rerunWasRequested = false;

        internal void StopRunning() => running = false;

        internal void RecordFailure(Exception exception)
        {
            exceptionDispatchInfo = ExceptionDispatchInfo.Capture(exception);
            faulted = true;
            running = false;
        }

        internal Task PrepareWakeSignalAsync()
        {
            rerunWasRequested = false;
            if (taskCompletionSource.Task.IsCompleted)
                taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return taskCompletionSource.Task;
        }
    }

    // Owns subscriptions, lifecycle transitions, batch publication, and the current run for one player.
    private sealed class PlayerLifetime
    {
        private readonly object gate = new();
        private PlayerRun? playerRun;
        private bool paused;
        private bool disposed;
        private bool startAdmissionBlocked;
        private bool startRequestedWhileBlocked;
        private long statusPublicationGeneration;
        private long refreshSequence;
        private long publishedRefreshSequence;
        private DriveQueueStatus driveQueueStatus = DriveQueueStatus.Empty;
        private Action? changed;

        internal DriveQueueStatus Status { get { lock (gate) return driveQueueStatus; } }
        internal bool IsPaused { get { lock (gate) return paused; } }
        internal PlayerRun? CurrentRun { get { lock (gate) return playerRun; } }

        internal void AddChanged(Action? value)
        {
            lock (gate) changed += value;
        }

        internal void RemoveChanged(Action? value)
        {
            lock (gate) changed -= value;
        }

        internal void Start(Func<PlayerRun, Task> startRun)
        {
            lock (gate) StartIfEligible(startRun);
        }

        internal DriveFailureSnapshot? CaptureFailure()
        {
            lock (gate) return playerRun?.Failure is { } capturedFailureDispatchInfo
                ? new DriveFailureSnapshot(capturedFailureDispatchInfo, playerRun.Task)
                : null;
        }

        internal void StartAfterCommit(ExceptionDispatchInfo? observedFailure, Func<PlayerRun, Task> startRun)
        {
            lock (gate)
            {
                if (!disposed && !paused && !startAdmissionBlocked && playerRun is { } activePlayerRun
                    && activePlayerRun.TryGetUnobservedFailure(out var unobservedFailure))
                {
                    // A later run's fault remains available to Start/WhenIdle; the move has already committed.
                    if (!ReferenceEquals(unobservedFailure, observedFailure)) return;
                    activePlayerRun.MarkFaultObserved();
                }
                StartIfEligible(startRun);
            }
        }

        private void StartIfEligible(Func<PlayerRun, Task> startRun)
        {
            if (disposed || paused) return;
            if (startAdmissionBlocked)
            {
                startRequestedWhileBlocked = true;
                return;
            }
            if (playerRun?.Running == true)
            {
                playerRun.RequestStart();
                return;
            }
            if (playerRun is not null && playerRun.TryGetUnobservedFailure(out var unobservedFailureDispatchInfo))
                unobservedFailureDispatchInfo.Throw();
            StartReplacementRun(startRun);
        }

        private void StartReplacementRun(Func<PlayerRun, Task> startRun)
        {
            var replacementRun = new PlayerRun();
            playerRun = replacementRun;
            replacementRun.SetTask(startRun(replacementRun));
        }

        internal PlayerRun? Pause()
        {
            lock (gate)
            {
                paused = true;
                var playerRun = this.playerRun;
                if (playerRun?.Running == true) playerRun.Cancel();
                return playerRun;
            }
        }

        internal void Resume(Func<PlayerRun, Task> startRun)
        {
            lock (gate)
            {
                paused = false;
                StartIfEligible(startRun);
            }
        }

        internal async Task RunWhileStartAdmissionBlockedAsync(
            Func<Task> action, Func<Task>? afterAction, Func<PlayerRun, Task> observeRun,
            Func<PlayerRun, Task> startRun, object owner)
        {
            ArgumentNullException.ThrowIfNull(action);
            PlayerRun? playerRun = null;
            var admissionBlocked = false;
            var actionCompleted = false;
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, owner);
                    startAdmissionBlocked = true;
                    startRequestedWhileBlocked = false;
                    admissionBlocked = true;
                    playerRun = RetireObservedFaultedRun(this.playerRun);
                    if (playerRun?.Running == true) playerRun.Cancel();
                }
                if (playerRun is not null) await observeRun(playerRun);
                await action();
                actionCompleted = true;
                if (afterAction is not null) await afterAction();
            }
            finally
            {
                if (admissionBlocked)
                {
                    lock (gate)
                    {
                        startAdmissionBlocked = false;
                        var shouldStart = actionCompleted && startRequestedWhileBlocked && !paused && !disposed;
                        startRequestedWhileBlocked = false;
                        if (shouldStart) StartIfEligible(startRun);
                    }
                }
            }
        }

        private PlayerRun? RetireObservedFaultedRun(PlayerRun? playerRun)
        {
            if (playerRun?.Failure is null || !playerRun.FaultObserved) return playerRun;
            if (ReferenceEquals(playerRun, this.playerRun)) this.playerRun = null;
            return null;
        }

        internal PlayerRun? CancelCurrentRun()
        {
            lock (gate)
            {
                var playerRun = this.playerRun;
                if (playerRun?.Running == true) playerRun.Cancel();
                return playerRun;
            }
        }

        internal void ResetCompletedCount(PlayerRun? stoppedRun)
        {
            lock (gate)
            {
                if (stoppedRun is not null) stoppedRun.ResetCompleted();
            }
        }

        internal bool IsStoppedCurrent(PlayerRun observedRun)
        {
            lock (gate) return !observedRun.Running && ReferenceEquals(observedRun, playerRun);
        }

        internal (PlayerRun? PlayerRun, long PublicationGeneration, long RefreshSequence) ReadPublicationSnapshot()
        {
            lock (gate) return (playerRun, statusPublicationGeneration, ++refreshSequence);
        }

        internal void PublishRefresh(
            (PlayerRun? PlayerRun, long PublicationGeneration, long RefreshSequence) snapshot,
            DriveQueueCounts driveQueueCounts) =>
            PublishStatus(snapshot.PlayerRun, driveQueueCounts, null,
                expectedPublicationGeneration: snapshot.PublicationGeneration,
                refreshSequence: snapshot.RefreshSequence);

        internal void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (this.playerRun is { Running: true } playerRun) playerRun.Cancel();
            }
        }

        internal void MarkFaultObserved(PlayerRun observedRun)
        {
            lock (gate)
            {
                if (observedRun.Task.IsFaulted) observedRun.MarkFaultObserved();
            }
        }

        internal void PrepareRunPass(PlayerRun playerRun)
        {
            lock (gate) playerRun.PreparePass();
        }

        internal void PublishIdle(PlayerRun playerRun, DriveQueueCounts driveQueueCounts)
        {
            DriveQueueState nextState;
            lock (gate) nextState = paused ? DriveQueueState.Paused : DriveQueueState.Idle;
            PublishStatus(playerRun, driveQueueCounts, null, nextState);
        }

        internal bool TryContinueRun(PlayerRun finishedRun, Func<PlayerRun, Task> startRun)
        {
            lock (gate)
            {
                if (finishedRun.RerunWasRequested && !finishedRun.IsCancellationRequested) return true;
                finishedRun.StopRunning();
                if (finishedRun.ShouldRestartAfterCancellation && ReferenceEquals(finishedRun, playerRun))
                    StartIfEligible(startRun);
                return false;
            }
        }

        internal void PublishFault(PlayerRun faultedRun, Exception exception)
        {
            Action? changedCallback = null;
            lock (gate)
            {
                faultedRun.RecordFailure(exception);
                if (ReferenceEquals(faultedRun, playerRun))
                {
                    driveQueueStatus = driveQueueStatus with { State = DriveQueueState.Faulted, Completed = faultedRun.Completed };
                    statusPublicationGeneration++;
                    changedCallback = changed;
                }
            }
            changedCallback?.Invoke();
        }

        internal Task PrepareBatchWakeSignalAsync(PlayerRun playerRun)
        {
            lock (gate) return playerRun.PrepareWakeSignalAsync();
        }

        internal void RecordBatchOutcome(PlayerRun playerRun, DriveBatchReport driveBatchReport)
        {
            lock (gate) playerRun.AddCompleted(driveBatchReport.Done);
        }

        internal void PublishBatchOutcome(
            PlayerRun playerRun, DriveBatchReport driveBatchReport, DriveQueueCounts driveQueueCounts,
            DriveQueueState state, string? activity = null) =>
            PublishStatus(playerRun, driveQueueCounts, activity ?? driveBatchReport.Activity, state);

        internal bool ShouldRunAgain(PlayerRun playerRun)
        {
            lock (gate) return playerRun.RerunWasRequested;
        }

        private void PublishStatus(PlayerRun? statusRun, DriveQueueCounts driveQueueCounts, string? activity,
            DriveQueueState? state = null, long? expectedPublicationGeneration = null, long? refreshSequence = null)
        {
            Action? changedCallback;
            lock (gate)
            {
                if (!ReferenceEquals(statusRun, playerRun)) return;
                if (expectedPublicationGeneration is long expectedGeneration
                    && expectedGeneration != statusPublicationGeneration) return;
                if (refreshSequence is long sequence && sequence <= publishedRefreshSequence) return;
                var effective = state ?? (statusRun?.Faulted == true ? DriveQueueState.Faulted
                    : paused ? DriveQueueState.Paused
                    : statusRun?.Running == true ? DriveQueueState.Running : DriveQueueState.Idle);
                var completed = statusRun?.Completed ?? 0;
                if (driveQueueCounts.Pending == 0 && driveQueueCounts.Failed == 0 && effective == DriveQueueState.Idle) completed = 0;
                driveQueueStatus = new(effective, driveQueueCounts.Pending, driveQueueCounts.Failed, completed, activity ?? "");
                if (refreshSequence is long publishedSequence)
                    publishedRefreshSequence = publishedSequence;
                else
                    statusPublicationGeneration++;
                changedCallback = changed;
            }
            changedCallback?.Invoke();
        }
    }
}
