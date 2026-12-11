// Maps the billing HTTP endpoints. Program.cs only configures services and middleware.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Library.Billing;

public static class BillingEndpoints
{
    // Only callers holding the service token reach /api, so the library server's actor header is trusted.
    public static string Actor(HttpContext context) =>
        AuditTrail.NormalizeActor(context.Request.Headers["X-Actor"].ToString());

    public static void MapBillingEndpoints(this WebApplication app)
    {
        app.MapGet("/health", (InvoiceStore store) =>
        {
            try { store.CheckHealth(); return Results.Ok(new { status = "ok" }); }
            catch (SqliteException) { return Results.Json(new { status = "unavailable" }, statusCode: 503); }
        });
        app.MapGet("/api/diagnostics/runtime", (InvoiceStore store, BillingWorkLimiter admission) =>
        {
            using var process = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            return Results.Ok(new { workingSetBytes = process.WorkingSet64,
                managedBytes = GC.GetTotalMemory(false), heapBytesAtLastGc = gc.HeapSizeBytes,
                committedBytesAtLastGc = gc.TotalCommittedBytes, totalAllocatedBytes = GC.GetTotalAllocatedBytes(),
                gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                threads = process.Threads.Count, threadPoolPending = ThreadPool.PendingWorkItemCount,
                sqliteVersion = store.SqliteVersion, journalMode = store.JournalMode,
                queuedRequests = admission.Statistics?.CurrentQueuedCount, queuedWrites = store.QueuedWrites });
        });
        // A quote is read-only: changing the assessment date must not create or alter invoices.
        app.MapGet("/api/loans/{loanId:int}/quote", (int loanId, string? asOf, InvoiceDesk desk,
            CancellationToken cancellation) => desk.Quote(loanId, asOf, cancellation));
        app.MapGet("/api/invoices/{loanId:int}", (int loanId, InvoiceStore store) =>
            store.Find(loanId) is { } invoice ? Results.Ok(invoice) : Results.NotFound());
        app.MapGet("/api/invoices/{loanId:int}/details", (int loanId, InvoiceStore store) =>
            store.Details(loanId) is { } details ? Results.Ok(details) : Results.NotFound());
        app.MapGet("/api/members/{patronId}/invoices", (string patronId, InvoiceStore store) =>
            PatronId.IsValid(patronId) ? Results.Ok(store.List(patronId)) : Results.BadRequest(new { error = "Use a 6-digit member ID." }));
        app.MapGet("/api/reports/invoices.xml", (InvoiceStore store) =>
            Results.Content(InvoiceXml.Export(store.ListAll()), "application/xml", System.Text.Encoding.UTF8));
        app.MapGet("/api/reports/monthly", (string? month, InvoiceStore store) =>
        {
            if (!DateOnly.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var periodStart))
                return Results.BadRequest(new { error = "Use month format yyyy-MM." });
            var nextMonth = periodStart.AddMonths(1);
            return Results.Ok(MonthlyReportCalculator.Create(store.ListAll(), periodStart, nextMonth));
        });
        app.MapPost("/api/invoices/{loanId:int}/payments", async (int loanId, PaymentRequest payment,
            InvoiceStore store, HttpContext context, CancellationToken cancellation) =>
            Results.Ok(await store.PayAsync(loanId, payment.RequestId, payment.Amount, payment.Currency,
                cancellation, Actor(context))));
        app.MapPost("/api/invoices/{loanId:int}/adjustments", async (int loanId, AdjustmentRequest adjustment,
            InvoiceStore store, HttpContext context, CancellationToken cancellation) =>
            Results.Ok(await store.AdjustAsync(loanId, adjustment, Actor(context), cancellation)));
        app.MapGet("/api/audit/loans/{loanId:int}", async (int loanId, InvoiceStore store, AccessLog accessLog,
            CancellationToken ct) => await accessLog.FlushAsync(TimeSpan.FromSeconds(2), ct)
                ? Results.Ok(store.AuditFor(loanId))
                : Results.Json(new { error = "Audit log is catching up. Retry shortly." }, statusCode: 503));
        app.MapGet("/api/payments/{requestId:guid}", (Guid requestId, InvoiceStore store) =>
            store.FindPayment(requestId.ToString("D")) is { } payment ? Results.Ok(payment) : Results.NotFound());

        // Returned loans remain discoverable even if billing was offline at return time.
        app.MapGet("/api/members/{patronId}/unbilled", async (string patronId, InvoiceStore store,
            IHttpClientFactory clients, CancellationToken cancellation) =>
        {
            if (!PatronId.IsValid(patronId)) return Results.BadRequest(new { error = "Use a 6-digit member ID." });
            try
            {
                var loans = await clients.CreateClient("library")
                    .GetFromJsonAsync<ReturnedLoan[]>($"api/billing/members/{patronId}/returned", cancellation);
                if (loans is null || loans.Any(loan => loan.Id <= 0 || loan.PatronId != patronId))
                    return Results.Problem("Invalid returned loan data.", statusCode: 502);
                return Results.Ok(loans.Where(loan => store.Find(loan.Id) is null));
            }
            catch (HttpRequestException) { return Results.Problem("Library service unavailable.", statusCode: 502); }
            catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
            { return Results.Problem("Library service timed out.", statusCode: 504); }
            catch (JsonException) { return Results.Problem("Invalid loan response.", statusCode: 502); }
            catch (NotSupportedException) { return Results.Problem("Invalid loan response format.", statusCode: 502); }
        });

        app.MapPost("/api/invoices/{loanId:int}", async (int loanId, InvoiceDesk desk, HttpContext context,
            CancellationToken ct) => Results.Ok(await desk.Issue(loanId, Actor(context), ct)));
    }
}

public record PaymentRequest(string? RequestId, decimal Amount, string? Currency);
public record ReturnedLoan(int Id, string Title,
    [property: JsonPropertyName("patron_id")] string PatronId,
    [property: JsonPropertyName("returned_date")] string ReturnedDate);

public record Loan(int Id,
    [property: JsonPropertyName("patron_id")] string? PatronId,
    [property: JsonPropertyName("due_date")] string? DueDate,
    [property: JsonPropertyName("returned_date")] string? ReturnedDate);
