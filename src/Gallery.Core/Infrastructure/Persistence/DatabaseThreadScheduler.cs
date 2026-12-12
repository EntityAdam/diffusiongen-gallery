using System.Collections.Concurrent;

namespace Gallery.Core.Infrastructure.Persistence;

/// <summary>
/// Runs catalog work on dedicated background threads instead of the shared thread pool.
/// </summary>
/// <remarks>
/// Both catalog drivers (Microsoft.Data.Sqlite and the native Turso driver) complete their <c>*Async</c> ADO.NET calls
/// synchronously, so awaiting them still blocks the calling thread. Running them here keeps that blocking away from
/// thread-pool threads and Blazor circuits. Awaits inside dispatched work resume on this scheduler, so a thread is
/// held only while native work runs; awaiting a gate releases it. Threads are added on demand, which prevents a caller
/// that holds a gate while waiting for catalog work from starving work that needs that gate, and retire when idle.
/// </remarks>
internal sealed class DatabaseThreadScheduler : TaskScheduler
{
    internal static DatabaseThreadScheduler Shared { get; } = new(maxThreads: 64, idleTimeout: TimeSpan.FromSeconds(30));

    [ThreadStatic] private static DatabaseThreadScheduler? currentThreadOwner;

    private readonly ConcurrentQueue<Task> scheduledTasks = new();
    private readonly SemaphoreSlim wake = new(0);
    private readonly Lock sync = new();
    private readonly TaskFactory taskFactory;
    private readonly int maxThreads;
    private readonly TimeSpan idleTimeout;
    private int threadCount;
    private int idleCount;

    internal DatabaseThreadScheduler(int maxThreads, TimeSpan idleTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxThreads, 1);
        this.maxThreads = maxThreads;
        this.idleTimeout = idleTimeout;
        taskFactory = new TaskFactory(CancellationToken.None, TaskCreationOptions.DenyChildAttach,
            TaskContinuationOptions.None, this);
    }

    public override int MaximumConcurrencyLevel => maxThreads;

    internal bool OwnsCurrentThread => ReferenceEquals(currentThreadOwner, this);

    internal int ThreadCount => Volatile.Read(ref threadCount);

    internal async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Nested catalog calls already run here; queueing them again would only add a hop.
        if (OwnsCurrentThread) return await operation();
        var task = taskFactory.StartNew(operation, cancellationToken).Unwrap();
        // ForceYielding keeps the caller's continuation off this scheduler's threads.
        return await task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
    }

    internal async Task RunAsync(Func<Task> operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OwnsCurrentThread)
        {
            await operation();
            return;
        }
        var task = taskFactory.StartNew(operation, cancellationToken).Unwrap();
        await task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
    }

    protected override void QueueTask(Task task)
    {
        scheduledTasks.Enqueue(task);
        lock (sync)
        {
            if (idleCount > 0)
            {
                idleCount--;
                wake.Release();
            }
            else if (threadCount < maxThreads)
            {
                threadCount++;
                new Thread(Work) { IsBackground = true, Name = "Gallery catalog" }.UnsafeStart();
            }
            // At capacity a busy thread takes the task when its current work completes.
        }
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
        OwnsCurrentThread && TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => scheduledTasks.ToArray();

    private void Work()
    {
        currentThreadOwner = this;
        while (true)
        {
            while (scheduledTasks.TryDequeue(out var task)) TryExecuteTask(task);
            lock (sync)
            {
                // A task queued after the drain found no idle thread; take it instead of waiting.
                if (!scheduledTasks.IsEmpty) continue;
                idleCount++;
            }
            if (wake.Wait(idleTimeout)) continue;
            lock (sync)
            {
                // QueueTask may have selected this thread between the timeout and this lock.
                if (wake.Wait(0)) continue;
                idleCount--;
                if (!scheduledTasks.IsEmpty) continue;
                threadCount--;
                return;
            }
        }
    }
}
