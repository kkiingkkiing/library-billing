// Waits briefly without occupying a thread when overloaded, then asks callers to retry if capacity is unavailable.
using System.Threading.RateLimiting;

namespace Library.Billing;

public sealed class BillingWorkLimiter(int permits, int queueLimit, TimeSpan waitTimeout) : IDisposable
{
    private readonly ConcurrencyLimiter limiter = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = permits, QueueLimit = queueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    public RateLimiterStatistics? Statistics => limiter.GetStatistics();

    public async ValueTask<RateLimitLease> EnterAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(waitTimeout);
        RateLimitLease lease;
        try { lease = await limiter.AcquireAsync(1, timeout.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw Busy(); }
        if (!lease.IsAcquired)
        {
            lease.Dispose();
            throw Busy();
        }
        // Requests cancelled while waiting do not start business processing.
        if (cancellation.IsCancellationRequested)
        {
            lease.Dispose();
            cancellation.ThrowIfCancellationRequested();
        }
        return lease;
    }

    private static BillingException Busy() => new(503,
        "Billing is busy. Check payment status and retry with the same request ID.", 1);

    public void Dispose() => limiter.Dispose();
}
