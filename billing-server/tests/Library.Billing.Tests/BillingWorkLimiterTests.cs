namespace Library.Billing.Tests;

public class BillingWorkLimiterTests
{
    [Fact]
    public async Task Bounded_queue_rejects_overflow_and_releases_cancelled_waits()
    {
        using var gate = new BillingWorkLimiter(1, 1, TimeSpan.FromSeconds(1));
        var active = await gate.EnterAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var waiting = gate.EnterAsync(cancellation.Token).AsTask();
        Assert.Equal(1, gate.Statistics!.CurrentQueuedCount);
        var full = await Assert.ThrowsAsync<BillingException>(async () => await gate.EnterAsync(CancellationToken.None));
        Assert.Equal((503, (int?)1), (full.StatusCode, full.RetryAfterSeconds));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, gate.Statistics!.CurrentQueuedCount);
        active.Dispose();
        using var next = await gate.EnterAsync(CancellationToken.None);
        Assert.True(next.IsAcquired);
    }

    [Fact]
    public async Task Expired_wait_returns_503_and_leaves_the_queue()
    {
        using var gate = new BillingWorkLimiter(1, 1, TimeSpan.FromMilliseconds(50));
        using var active = await gate.EnterAsync(CancellationToken.None);
        var error = await Assert.ThrowsAsync<BillingException>(async () => await gate.EnterAsync(CancellationToken.None));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(0, gate.Statistics!.CurrentQueuedCount);
    }
}
