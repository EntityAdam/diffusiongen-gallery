using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Tests;

public sealed class DatabaseThreadSchedulerTests
{
    [Fact]
    public async Task Catalog_work_and_its_continuations_run_on_dedicated_threads()
    {
        var scheduler = new DatabaseThreadScheduler(maxThreads: 2, idleTimeout: TimeSpan.FromSeconds(1));

        var (started, resumed) = await scheduler.RunAsync(async () =>
        {
            var before = (Thread.CurrentThread.IsThreadPoolThread, scheduler.OwnsCurrentThread);
            await Task.Yield();
            return (before, (Thread.CurrentThread.IsThreadPoolThread, scheduler.OwnsCurrentThread));
        });

        Assert.Equal((false, true), started);
        Assert.Equal((false, true), resumed);
        Assert.False(scheduler.OwnsCurrentThread);
    }

    [Fact]
    public async Task Awaiting_a_gate_releases_the_thread_for_work_queued_by_the_gate_holder()
    {
        var scheduler = new DatabaseThreadScheduler(maxThreads: 1, idleTimeout: TimeSpan.FromSeconds(1));
        using var gate = new SemaphoreSlim(0, 1);

        var waiting = scheduler.RunAsync(async () =>
        {
            await gate.WaitAsync();
            gate.Release();
            return "gated";
        });
        var queued = await scheduler.RunAsync(() => Task.FromResult("queued")).WaitAsync(TimeSpan.FromSeconds(5));
        gate.Release();

        Assert.Equal("queued", queued);
        Assert.Equal("gated", await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Idle_threads_retire()
    {
        var scheduler = new DatabaseThreadScheduler(maxThreads: 2, idleTimeout: TimeSpan.FromMilliseconds(50));

        await scheduler.RunAsync(() => Task.CompletedTask);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (scheduler.ThreadCount != 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(0, scheduler.ThreadCount);
    }
}
