// 과부하 시 스레드를 점유하지 않고 잠깐 기다린 뒤, 처리 여력이 없으면 재시도를 안내합니다.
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
        // 대기 중 연결이 끊긴 요청은 업무 처리를 시작하지 않습니다.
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
