using System.Diagnostics;
using Gallery.Core.Features.Ingestion.Gateways;

namespace Gallery.Tests;

// Scoped class admission: an unassociated process deterministically faults both execution and cleanup.
// Public video operations always start a process, so this narrow lifecycle failure cannot be arranged there.
[Trait("Category", "class_test")]
public static class VideoCleanupContracts
{
    [Fact]
    public static async Task ProcessExecution_WhenExecutionAndCleanupBothFail_ThenPreservesBothCauses()
    {
        // Arrange
        using var process = new Process();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(
            () => VideoTools.ExecuteProcessAsync(process, "test-tool", CancellationToken.None));

        Assert.Contains("test-tool", aggregate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", aggregate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Collection(aggregate.InnerExceptions,
            primary => Assert.IsType<InvalidOperationException>(primary),
            cleanup => Assert.IsType<InvalidOperationException>(cleanup));
        Assert.Contains("StandardOut", aggregate.InnerExceptions[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("process", aggregate.InnerExceptions[1].Message, StringComparison.OrdinalIgnoreCase);
    }
}
