using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Library.Billing;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Globalization;
using Microsoft.AspNetCore.DataProtection;

// A probe subprocess must not initialize or mutate the application's database.
if (args.Contains("--health-check"))
{
    try
    {
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        using var response = await probe.GetAsync("http://127.0.0.1:8080/health");
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch { Environment.ExitCode = 1; }
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddHttpContextAccessor();
builder.Services.AddTransient<LibraryHttpHandler>();
var databasePath = builder.Configuration["BillingDatabase"] ??
    Path.Combine(builder.Environment.ContentRootPath, "data", "billing.db");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
var keysPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "keys");
Directory.CreateDirectory(keysPath);
if (!OperatingSystem.IsWindows())
    File.SetUnixFileMode(keysPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath))
    .SetApplicationName("ProjectLib.Billing");
builder.Services.AddSingleton(new InvoiceStore(databasePath));
builder.Services.AddSingleton<AccessLog>();
builder.Services.AddHostedService(services => services.GetRequiredService<AccessLog>());
builder.Services.AddSingleton(_ => new BillingWorkLimiter(128, 2048, TimeSpan.FromSeconds(2)));
// Separate credentials per direction; both fall back to the legacy shared BillingServiceToken.
// LibraryReadToken is presented to the library reader; BillingApiToken is required from callers of /api.
var libraryReadToken = builder.Configuration["LibraryReadToken"] is { Length: > 0 } read ? read
    : builder.Configuration["BillingServiceToken"] ?? "";
var billingApiToken = builder.Configuration["BillingApiToken"] is { Length: > 0 } api ? api
    : builder.Configuration["BillingServiceToken"] ?? "";
builder.Services.AddHttpClient("library", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["LibraryBaseUrl"] ?? "http://127.0.0.1:5050/");
    client.DefaultRequestHeaders.Add("X-Service-Token", libraryReadToken);
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    // Gunicorn's default keep-alive is 2 seconds. Retire idle connections sooner
    // so requests at that boundary do not race the upstream's idle close.
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(1)
}).AddHttpMessageHandler<LibraryHttpHandler>();
builder.Services.AddRazorPages();
builder.Services.AddScoped<InvoiceDesk>();
var app = builder.Build();
if (billingApiToken.Length > 0 && billingApiToken == libraryReadToken)
    app.Logger.LogWarning("shared_service_credential: set separate BillingApiToken and LibraryReadToken");
app.Use(async (context, next) =>
{
    var supplied = context.Request.Headers["X-Request-ID"].ToString();
    context.TraceIdentifier = Regex.IsMatch(supplied, "\\A[A-Za-z0-9_-]{1,64}\\z")
        ? supplied : Guid.NewGuid().ToString("N");
    context.Response.Headers["X-Request-ID"] = context.TraceIdentifier;
    var started = Stopwatch.StartNew();
    try { await next(context); }
    finally
    {
        if (context.Request.Path != "/health" || context.Response.StatusCode >= 500)
            app.Logger.Log(context.Response.StatusCode >= 500 ? LogLevel.Error : LogLevel.Information,
                "request request_id={RequestId} method={Method} route={Route} status={Status} duration_ms={DurationMs}",
                context.TraceIdentifier, context.Request.Method,
                (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched",
                context.Response.StatusCode, started.Elapsed.TotalMilliseconds);
    }
});
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (BillingException error)
    {
        context.Response.StatusCode = error.StatusCode;
        if (error.RetryAfterSeconds is { } retry)
            context.Response.Headers.RetryAfter = retry.ToString();
        await context.Response.WriteAsJsonAsync(new { error = error.Message });
    }
    catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
    {
        context.Response.StatusCode = 503;
        context.Response.Headers.RetryAfter = "1";
        await context.Response.WriteAsJsonAsync(new { error = "Billing is busy. Check the payment status before retrying." });
    }
    catch (Exception error) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError(error, "Unhandled billing failure request_id={RequestId}", context.TraceIdentifier);
        context.Response.StatusCode = 500;
        await context.Response.WriteAsJsonAsync(new { error = "Billing service failed." });
    }
});
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        var token = billingApiToken;
        var supplied = context.Request.Headers["X-Service-Token"].ToString();
        if (string.IsNullOrEmpty(token) || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(supplied)))
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new { error = "Use the library website to access billing." });
            return;
        }
    }
    await next(context);
});
// Logs every read of invoice, payment, report and audit data with the caller and outcome.
// Events are buffered so an external database lock does not block reads; a full buffer refuses the read.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.StartsWithSegments("/api")
        && context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route }
        && Regex.IsMatch(route, "^/api/(invoices|members/\\{patronId\\}/invoices|payments|reports|audit)(/|$)"))
    {
        var loanId = context.Request.RouteValues.TryGetValue("loanId", out var value)
            && int.TryParse(value?.ToString(), out var parsed) ? parsed : (int?)null;
        context.Response.OnStarting(() =>
        {
            var recorded = context.RequestServices.GetRequiredService<AccessLog>().TryRecord(new(
                AuditTrail.Now(), Actor(context), "read " + route, loanId, context.TraceIdentifier,
                context.Response.StatusCode, context.Request.Path.Value));
            if (!recorded)
            {
                app.Logger.LogError("access_log_full request_id={RequestId} route={Route}", context.TraceIdentifier, route);
                context.Abort();
            }
            return Task.CompletedTask;
        });
    }
    await next(context);
});
// Limit business requests. Health checks and diagnostics use separate paths.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") &&
        !context.Request.Path.StartsWithSegments("/api/diagnostics"))
    {
        using var lease = await context.RequestServices.GetRequiredService<BillingWorkLimiter>()
            .EnterAsync(context.RequestAborted);
        await next(context);
    }
    else await next(context);
});
var localPublishedPort = builder.Configuration.GetValue<bool>("LocalPublishedPort");
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api") &&
        ((!localPublishedPort && (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))) ||
         context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]")))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next(context);
});
app.MapRazorPages();
app.UseStaticFiles();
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
app.MapGet("/api/loans/{loanId:int}/quote", async (int loanId, string? asOf,
    IHttpClientFactory clients, CancellationToken cancellation) =>
{
    var assessed = LateFeeCalculator.TorontoDate(DateTimeOffset.UtcNow);
    if (asOf is not null && !DateOnly.TryParseExact(asOf, "yyyy-MM-dd", out assessed))
        return Results.BadRequest(new { error = "Use a valid YYYY-MM-DD assessment date." });
    try
    {
        using var response = await clients.CreateClient("library").GetAsync($"api/billing/loans/{loanId}", cancellation);
        if (response.StatusCode == HttpStatusCode.NotFound) return Results.NotFound();
        if (!response.IsSuccessStatusCode) return Results.Problem("Library service unavailable.", statusCode: 502);
        var loan = await response.Content.ReadFromJsonAsync<Loan>(cancellation);
        if (loan is null || loan.Id != loanId || !ValidPatron(loan.PatronId)
            || !DateOnly.TryParseExact(loan.DueDate, "yyyy-MM-dd", out var due))
            return Results.Problem("Invalid loan data.", statusCode: 502);
        if (loan.ReturnedDate is not null)
        {
            if (!DateOnly.TryParseExact(loan.ReturnedDate, "yyyy-MM-dd", out assessed))
                return Results.Problem("Invalid return date.", statusCode: 502);
        }
        var quote = LateFeeCalculator.Calculate(due, assessed);
        return Results.Ok(new { loanId, dueDate = due.ToString("yyyy-MM-dd"),
            assessedDate = assessed.ToString("yyyy-MM-dd"), isEstimate = loan.ReturnedDate is null,
            quote.DaysOverdue, quote.Amount, quote.Currency });
    }
    catch (HttpRequestException) { return Results.Problem("Library service unavailable.", statusCode: 502); }
    catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
    { return Results.Problem("Library service timed out.", statusCode: 504); }
    catch (JsonException) { return Results.Problem("Invalid loan response.", statusCode: 502); }
    catch (NotSupportedException) { return Results.Problem("Invalid loan response format.", statusCode: 502); }
});
app.MapGet("/api/invoices/{loanId:int}", (int loanId, InvoiceStore store) =>
    store.Find(loanId) is { } invoice ? Results.Ok(invoice) : Results.NotFound());
app.MapGet("/api/invoices/{loanId:int}/details", (int loanId, InvoiceStore store) =>
    store.Details(loanId) is { } details ? Results.Ok(details) : Results.NotFound());
app.MapGet("/api/members/{patronId}/invoices", (string patronId, InvoiceStore store) =>
    ValidPatron(patronId) ? Results.Ok(store.List(patronId)) : Results.BadRequest(new { error = "Use a 6-digit member ID." }));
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
    if (!ValidPatron(patronId)) return Results.BadRequest(new { error = "Use a 6-digit member ID." });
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
app.Run();

// Only callers holding the service token reach /api, so the library server's actor header is trusted.
static string Actor(HttpContext context) => AuditTrail.NormalizeActor(context.Request.Headers["X-Actor"].ToString());

static bool ValidPatron(string? value) => value is { Length: 6 } && value.All(c => c is >= '0' and <= '9');

record PaymentRequest(string? RequestId, decimal Amount, string? Currency);
record ReturnedLoan(int Id, string Title,
    [property: JsonPropertyName("patron_id")] string PatronId,
    [property: JsonPropertyName("returned_date")] string ReturnedDate);

record Loan(int Id,
    [property: JsonPropertyName("patron_id")] string? PatronId,
    [property: JsonPropertyName("due_date")] string? DueDate,
    [property: JsonPropertyName("returned_date")] string? ReturnedDate);
