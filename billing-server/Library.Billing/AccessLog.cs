// Buffers read-access audit events so reads stay available while another writer holds the database.
using Microsoft.Data.Sqlite;
using System.Threading.Channels;

namespace Library.Billing;

public sealed class AccessLog(InvoiceStore store, ILogger<AccessLog> logger) : BackgroundService
{
    public const int Capacity = 10_000;
    private readonly Channel<AccessEntry> queue = Channel.CreateBounded<AccessEntry>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long accepted;
    private long written;

    public long Pending => Interlocked.Read(ref accepted) - Interlocked.Read(ref written);

    // Returns false when the buffer is full; the caller must then refuse to serve the read.
    public bool TryRecord(AccessEntry entry)
    {
        Interlocked.Increment(ref accepted);
        if (queue.Writer.TryWrite(entry)) return true;
        Interlocked.Decrement(ref accepted);
        return false;
    }

    // Waits until every event accepted before this call is stored, so audit queries see them.
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken ct)
    {
        var target = Interlocked.Read(ref accepted);
        var deadline = DateTime.UtcNow + timeout;
        while (Interlocked.Read(ref written) < target)
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10, ct);
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<AccessEntry>(256);
        // Drains everything accepted, including after shutdown starts; events are never dropped.
        while (await queue.Reader.WaitToReadAsync(CancellationToken.None))
        {
            while (batch.Count < 256 && queue.Reader.TryRead(out var entry)) batch.Add(entry);
            for (var delay = 50; ; delay = Math.Min(delay * 2, 1000))
            {
                try { store.RecordAccess(batch); break; }
                catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
                {
                    logger.LogWarning("access_log_retry pending={Pending} delay_ms={DelayMs}", Pending, delay);
                    await Task.Delay(delay, CancellationToken.None);
                }
            }
            Interlocked.Add(ref written, batch.Count);
            batch.Clear();
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }
}
