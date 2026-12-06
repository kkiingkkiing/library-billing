// Checks the billing service's calculations, duplicate prevention, and storage reliability.
using Library.Billing;
using System.Text.Json;
using System.Xml.Linq;

var due = new DateOnly(2026, 11, 22);
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}
// Checks late-fee rules and Toronto date conversion.
Check(LateFeeCalculator.Calculate(due, due).Amount == 0m, "due day is free");
Check(LateFeeCalculator.Calculate(due, due.AddDays(-1)).Amount == 0m, "early return is free");
Check(LateFeeCalculator.Calculate(due, due.AddDays(3)).Amount == 1.50m, "three calendar days");
Check(LateFeeCalculator.Calculate(due, due.AddDays(100)).Amount == 20m, "fee cap");
var instant = DateTimeOffset.Parse("2026-11-23T00:30:00Z");
Check(LateFeeCalculator.TorontoDate(instant) == due, "UTC next day is still Toronto due day");
Check(LateFeeCalculator.TorontoDate(DateTimeOffset.Parse("2026-03-08T07:30:00Z"))
    == new DateOnly(2026, 3, 8), "DST date");
// A versionless database from the previous release keeps its invoice and payment rows.
var legacyPath = Path.Combine(Path.GetTempPath(), $"billing-legacy-{Guid.NewGuid()}.db");
try
{
    var legacyInvoice = new Invoice(900, "987654", "2026-11-20", "2026-11-23", 3, 1.50m, "USD");
    var legacyPayment = new Payment(Guid.NewGuid().ToString("D"), legacyInvoice.LoanId,
        legacyInvoice.Amount, legacyInvoice.Currency, "2026-11-23T17:00:00Z");
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={legacyPath}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE invoices (
              loan_id INTEGER PRIMARY KEY, patron_id TEXT NOT NULL,
              due_date TEXT NOT NULL, returned_date TEXT NOT NULL,
              days_overdue INTEGER NOT NULL, amount_cents INTEGER NOT NULL,
              currency TEXT NOT NULL, issued_at TEXT NOT NULL DEFAULT '');
            CREATE INDEX ix_invoices_patron_loan ON invoices(patron_id, loan_id DESC);
            CREATE TABLE payments (
              request_id TEXT PRIMARY KEY, loan_id INTEGER NOT NULL UNIQUE,
              amount_cents INTEGER NOT NULL CHECK(amount_cents > 0),
              currency TEXT NOT NULL, paid_at TEXT NOT NULL,
              FOREIGN KEY(loan_id) REFERENCES invoices(loan_id));
            INSERT INTO invoices (loan_id,patron_id,due_date,returned_date,days_overdue,amount_cents,currency,issued_at)
              VALUES (900,'987654','2026-11-20','2026-11-23',3,150,'USD','2026-11-23T17:00:00Z');
            INSERT INTO payments (request_id,loan_id,amount_cents,currency,paid_at)
              VALUES ($request,900,150,'USD','2026-11-23T17:00:00Z');
            """;
        command.Parameters.AddWithValue("$request", legacyPayment.RequestId);
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA user_version";
        Check((long)command.ExecuteScalar()! == 0, "legacy database starts without a schema version");
    }
    using (var store = new InvoiceStore(legacyPath))
    {
        Check(store.Find(legacyInvoice.LoanId) == legacyInvoice, "legacy invoice survives schema upgrade");
        Check(store.FindPayment(legacyPayment.RequestId) == legacyPayment, "legacy payment survives schema upgrade");
        var migratedInvoice = store.Find(legacyInvoice.LoanId)!;
        Check(migratedInvoice.Policy == "toronto-calendar-usd-v1" && migratedInvoice.DailyRate == 0.50m
            && migratedInvoice.MaximumFee == 20m, "legacy invoice receives the v1 fee policy");
        Check(store.Details(legacyInvoice.LoanId)!.IssuedBy == "legacy" && store.AuditFor(legacyInvoice.LoanId).Count == 0,
            "legacy invoice is marked as having no recorded issuer");
    }
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={legacyPath}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        Check((long)command.ExecuteScalar()! == 4, "legacy database migrates through every schema version");
    }
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.Delete(legacyPath);
}
// Uses a temporary database instead of production data.
var path = Path.Combine(Path.GetTempPath(), $"billing-check-{Guid.NewGuid()}.db");
try
{
    var store = new InvoiceStore(path);
    Check(store.JournalMode == "wal", "WAL enabled");
    Console.WriteLine($"SQLite native version {store.SqliteVersion}");
    var invoice = new Invoice(1, "123456", "2026-11-20", "2026-11-23", 3, 1.50m, "USD");
    // Confirms concurrent invoice requests leave only one invoice.
    Parallel.For(0, 12, _ => store.CreateOrGet(invoice, "user:7:admin"));
    Check(store.Find(1) == invoice, "concurrent duplicate requests preserve one invoice");
    Check(store.Details(1)!.IssuedBy == "user:7:admin"
        && store.AuditFor(1) is [{ Action: "invoice.issued", Actor: "user:7:admin" }],
        "issuer is stored and duplicate issue requests add one audit event");
    Check(store.CreateOrGet(invoice with { Amount = 10m }) == invoice, "finalized amount stays fixed");
    Check(new InvoiceStore(path).Find(1) == invoice, "invoice survives store restart");
    var changedPolicy = FeePolicy.Current with
    { Version = "toronto-calendar-usd-v2", DailyRateCents = 75, MaximumFeeCents = 3000 };
    Check(LateFeeCalculator.Calculate(due, due.AddDays(100), changedPolicy).Amount == 30m
        && store.Find(1) is { Policy: "toronto-calendar-usd-v1", DailyRate: 0.50m, MaximumFee: 20m },
        "issued invoice retains its v1 policy after a newer policy is used");
    using (var invoiceJson = JsonDocument.Parse(JsonSerializer.Serialize(
        store.Find(1), new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        Check(invoiceJson.RootElement.TryGetProperty("dailyRate", out _)
            && invoiceJson.RootElement.TryGetProperty("maximumFee", out _)
            && invoiceJson.RootElement.TryGetProperty("policy", out _),
            "invoice JSON keeps the existing fee-policy field names");
    void Reject(Action action, int status, string name)
    {
        try { action(); throw new Exception($"Expected rejection: {name}"); }
        catch (BillingException error) { Check(error.StatusCode == status, name); }
    }
    // Confirms invalid amounts, request IDs, and currencies are rejected.
    Reject(() => store.CreateOrGet(invoice with { LoanId = 2, Amount = 1.005m }), 400, "fractional cents rejected");
    Reject(() => store.Pay(1, "invalid", 1.5m, "USD"), 400, "invalid request ID rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), -1m, "USD"), 400, "negative payment rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), 1.505m, "USD"), 400, "payment precision rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), 1.5m, "CAD"), 400, "wrong currency rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), 1m, "USD"), 409, "partial payment rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), 2m, "USD"), 409, "overpayment rejected");
    Reject(() => store.Pay(999, Guid.NewGuid().ToString(), 1m, "USD"), 404, "missing invoice rejected");
    // Confirms concurrent payments are recorded once with either the same or different request IDs.
    var request = Guid.NewGuid().ToString();
    Parallel.For(0, 12, _ => store.Pay(1, request, 1.5m, "USD"));
    var paid = store.FindPayment(request)!;
    Check(paid.Amount == 1.5m && store.Details(1)!.Balance == 0m, "same-key concurrent payment applied once");
    Check(store.AuditFor(1).Count(e => e.Action == "payment.recorded" && e.RequestId == paid.RequestId) == 1,
        "payment retries add one audit event");
    Check(new InvoiceStore(path).Pay(1, request.ToUpperInvariant(), 1.5m, "USD") == paid, "restart and response-loss retry returns original receipt");
    Reject(() => store.Pay(1, request, 2m, "USD"), 409, "same key different amount rejected");
    Reject(() => store.Pay(2, request, 1.5m, "USD"), 409, "same key different loan rejected");
    Reject(() => store.Pay(1, Guid.NewGuid().ToString(), 1.5m, "USD"), 409, "paid invoice rejects new request key");
    store.CreateOrGet(invoice with { LoanId = 2 });
    int successes = 0, conflicts = 0;
    Parallel.For(0, 12, _ => {
        try { store.Pay(2, Guid.NewGuid().ToString(), 1.5m, "USD"); Interlocked.Increment(ref successes); }
        catch (BillingException error) when (error.StatusCode == 409) { Interlocked.Increment(ref conflicts); }
    });
    Check(successes == 1 && conflicts == 11, "different-key concurrent payments have one winner");
    // Confirms zero-amount invoice status and payment rejection.
    store.CreateOrGet(invoice with { LoanId = 3, Amount = 0, DaysOverdue = 0 });
    Check(store.Details(3)!.Status == "no_payment_required", "zero invoice is not unpaid");
    Reject(() => store.Pay(3, Guid.NewGuid().ToString(), 0m, "USD"), 400, "zero invoice cannot be paid");
    // Injects a write failure to confirm rollback and retry behavior.
    store.CreateOrGet(invoice with { LoanId = 4 });
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_payment AFTER INSERT ON payments WHEN NEW.loan_id=4 BEGIN SELECT RAISE(ABORT, 'injected failure'); END";
        command.ExecuteNonQuery();
        var failedRequest = Guid.NewGuid().ToString();
        try { store.Pay(4, failedRequest, 1.5m, "USD"); throw new Exception("Expected injected failure"); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        Check(store.FindPayment(failedRequest) is null && store.Details(4)!.Balance == 1.5m, "failed insert rolls back with unchanged balance");
        Check(!store.AuditFor(4).Any(e => e.Action == "payment.recorded"), "failed payment leaves no audit event");
        command.CommandText = "DROP TRIGGER fail_payment"; command.ExecuteNonQuery();
        Check(store.Pay(4, failedRequest, 1.5m, "USD").Amount == 1.5m, "retry after rollback succeeds");
    }
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous";
        Check((long)command.ExecuteScalar()! == 2, "FULL durability retained");
        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        command.CommandText = "UPDATE invoices SET amount_cents=200 WHERE loan_id=3";
        command.ExecuteNonQuery();
        Check(store.Details(3)!.Invoice.Amount == 0, "WAL reader sees committed data while writer holds transaction");
        transaction.Rollback();
    }
    var asyncKey = Guid.NewGuid().ToString();
    store.CreateOrGet(invoice with { LoanId = 10, PatronId = "654321" });
    var receipts = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
        store.PayAsync(10, asyncKey, 1.5m, "USD", CancellationToken.None))));
    Check(receipts.All(x => x == receipts[0]), "async writer queue preserves concurrent payment idempotency");
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        try { await store.PayAsync(4, Guid.NewGuid().ToString(), 1.5m, "USD", cancelled.Token); throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException) { }
        Check(store.Details(4)!.Payment is not null, "cancelled admission leaves existing payment unchanged");
    }
    Check(store.List("999999").Count == 0 && store.List("123456").Count == 4, "member invoice filtering");
    store.CreateOrGet(invoice with { LoanId = 5 });
    store.CreateOrGet(invoice with { LoanId = 6, PatronId = "654321" });
    var listing = store.List("123456");
    Check(listing.Select(x => x.Invoice.LoanId).SequenceEqual(new[] { 5, 4, 3, 2, 1 }),
        "joined list preserves member filter and descending order");
    Check(listing.All(x => x == store.Details(x.Invoice.LoanId)) && store.Details(999) is null,
        "joined detail and list agree including absent invoice");
    Check(listing[0].Payment is null && listing[0].Balance == 1.5m && listing[0].Status == "unpaid"
        && listing[^1].Payment == paid && listing[^1].Status == "paid"
        && listing[2].Status == "no_payment_required", "left join preserves unpaid, paid and zero-fee rows");
    var exportTime = DateTimeOffset.Parse("2026-12-01T12:00:00-05:00");
    var export = XDocument.Parse(InvoiceXml.Export(store.ListAll(), exportTime));
    var exportRoot = export.Root!;
    var exportedInvoice = exportRoot.Elements("invoice")
        .Single(x => (int)x.Element("loanId")! == 1);
    Check((string?)exportRoot.Attribute("schemaVersion") == "1.1"
        && exportRoot.Elements("invoice").Count() == 7, "XML export has a versioned complete invoice list");
    Check((string?)exportRoot.Attribute("generatedAtUtc") == "2026-12-01T17:00:00.0000000+00:00"
        && (string?)exportedInvoice.Attribute("invoiceId") == "INV-00000001"
        && (string?)exportedInvoice.Element("returnedDate") == "2026-11-23"
        && (string?)exportedInvoice.Element("amount")?.Attribute("currency") == "USD"
        && (string?)exportedInvoice.Element("amount") == "1.50"
        && (string?)exportedInvoice.Element("status") == "paid"
        && (string?)exportedInvoice.Element("payment")?.Attribute("requestId") == paid.RequestId,
        "XML export includes stable identifiers, amounts, currency, return date and payment");
    var escaped = XDocument.Parse(InvoiceXml.Export(
        [new InvoiceDetails(invoice with { PatronId = "A&B<" }, null, "2026-11-23T17:00:00Z")], exportTime));
    Check((string?)escaped.Root!.Element("invoice")!.Element("patronId") == "A&B<",
        "XML export safely escapes user-controlled text");
    // Corrections are appended; invoice and payment rows never change.
    AdjustmentRequest Adj(string kind, decimal amount, string? id = null) =>
        new(id ?? Guid.NewGuid().ToString(), kind, amount, "USD", "Billing correction");
    var ledger = invoice with { PatronId = "555555" };
    store.CreateOrGet(ledger with { LoanId = 20 });
    store.Adjust(20, Adj("waiver", 0.50m), "user:7:admin");
    Check(store.Details(20) is { Balance: 1.00m, Status: "unpaid" } && store.Find(20)!.Amount == 1.50m,
        "partial waiver lowers balance and keeps the original invoice amount");
    Reject(() => store.Pay(20, Guid.NewGuid().ToString(), 1.5m, "USD"), 409, "payment must match balance after waiver");
    var afterWaiver = store.Pay(20, Guid.NewGuid().ToString(), 1.0m, "USD");
    Check(store.Details(20) is { Balance: 0m, Status: "paid" }, "paying the reduced balance settles the invoice");
    Reject(() => store.Adjust(20, Adj("waiver", 0.10m)), 409, "paid invoice cannot be waived");
    Reject(() => store.Adjust(20, Adj("refund", 1.01m)), 409, "refund cannot exceed amount paid");
    var refundId = Guid.NewGuid().ToString();
    var refund = store.Adjust(20, Adj("refund", 0.40m, refundId), "user:7:admin");
    Check(store.Adjust(20, Adj("refund", 0.40m, refundId.ToUpperInvariant())) == refund,
        "refund retry with the same ID returns the original");
    Reject(() => store.Adjust(20, Adj("refund", 0.60m, refundId)), 409, "same adjustment ID with different amount rejected");
    Check(store.Details(20) is { Balance: 0m, Refunded: 0.40m, Status: "partially_refunded" }
        && store.FindPayment(afterWaiver.RequestId) == afterWaiver, "partial refund keeps the payment record");
    Reject(() => store.Adjust(20, Adj("refund", 0.61m)), 409, "total refunds cannot exceed payment");
    store.Adjust(20, Adj("refund", 0.60m));
    Check(store.Details(20)!.Status == "refunded", "full refund is shown as refunded");
    store.CreateOrGet(ledger with { LoanId = 21 });
    Reject(() => store.Adjust(21, Adj("void", 1.00m)), 409, "void must cancel the full outstanding amount");
    Reject(() => store.Adjust(21, Adj("refund", 1.00m)), 409, "unpaid invoice cannot be refunded");
    store.Adjust(21, Adj("void", 1.50m));
    Check(store.Details(21) is { Balance: 0m, Status: "void" }, "void cancels the invoice");
    Reject(() => store.Pay(21, Guid.NewGuid().ToString(), 1.5m, "USD"), 409, "void invoice cannot be paid");
    Reject(() => store.Adjust(21, Adj("waiver", 0.10m)), 409, "void invoice takes no further adjustments");
    store.CreateOrGet(ledger with { LoanId = 22 });
    store.Adjust(22, Adj("waiver", 1.50m));
    Check(store.Details(22)!.Status == "waived", "fully waived invoice needs no payment");
    Reject(() => store.Pay(22, Guid.NewGuid().ToString(), 1.5m, "USD"), 409, "fully waived invoice cannot be paid");
    Reject(() => store.Adjust(22, new(Guid.NewGuid().ToString(), "waiver", 0.1m, "USD", " ")), 400, "adjustment needs a reason");
    Reject(() => store.Adjust(22, Adj("credit", 0.1m)), 400, "unknown adjustment kind rejected");
    store.CreateOrGet(ledger with { LoanId = 23 });
    int voids = 0, voidConflicts = 0;
    Parallel.For(0, 8, _ => {
        try { store.Adjust(23, Adj("void", 1.5m)); Interlocked.Increment(ref voids); }
        catch (BillingException error) when (error.StatusCode == 409) { Interlocked.Increment(ref voidConflicts); }
    });
    Check(voids == 1 && voidConflicts == 7, "concurrent voids have one winner");
    Check(store.AuditFor(20).Count(e => e.Action.StartsWith("adjustment.")) == 3, "each adjustment is audited once");
    store.CreateOrGet(ledger with { LoanId = 24 });
    var period = DateOnly.FromDateTime(DateTime.UtcNow);
    var monthStart = new DateOnly(period.Year, period.Month, 1);
    var month = MonthlyReportCalculator.Create(store.List("555555"), monthStart.AddMonths(-1), monthStart.AddMonths(2))
        .Currencies.Single();
    Check(month is { Billed: 7.50m, Discounts: 6.00m, Payments: 1.00m, Refunds: 1.00m, ClosingBalance: 1.50m }
        && month.AdjustmentDetails.Count == 6, "monthly report reconciles waivers, voids and refunds");
    Check(store.List("555555").Sum(x => x.Balance) == month.ClosingBalance, "report closing balance matches invoice balances");
    var ledgerXml = XDocument.Parse(InvoiceXml.Export(store.List("555555"), exportTime));
    Check(ledgerXml.Root!.Elements("invoice").Single(x => (int)x.Element("loanId")! == 20)
        .Elements("adjustment").Count() == 3, "XML export lists appended adjustments");
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        foreach (var tamper in new[] { "UPDATE adjustments SET amount_cents=1", "DELETE FROM adjustments",
                                       "UPDATE payments SET amount_cents=1", "DELETE FROM payments" })
        {
            command.CommandText = tamper;
            try { command.ExecuteNonQuery(); throw new Exception("Expected append-only rejection: " + tamper); }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.Message.Contains("append-only")) { }
        }
        Check(true, "adjustments and payments cannot be edited or deleted");
    }
    store.RecordAccess([new(AuditTrail.Now(), "user:7:admin", "read /api/invoices/{loanId:int}", 1, "req-1", 200, "/api/invoices/1")]);
    Check(store.AuditFor(1)[^1] is { Action: "read /api/invoices/{loanId:int}", Status: 200, RequestId: "req-1" },
        "reads are recorded with caller and status");
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        foreach (var tamper in new[] { "UPDATE audit_events SET actor='someone-else'", "DELETE FROM audit_events" })
        {
            command.CommandText = tamper;
            try { command.ExecuteNonQuery(); throw new Exception("Expected append-only audit rejection"); }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.Message.Contains("append-only")) { }
        }
        Check(store.AuditFor(1).Count >= 3, "audit events cannot be edited or deleted");
    }
    Check(AuditTrail.NormalizeActor("user:7:admin") == "user:7:admin"
        && AuditTrail.NormalizeActor("user:7:root") == AuditTrail.Unidentified
        && AuditTrail.NormalizeActor(null) == AuditTrail.Unidentified, "only well-formed actor names are recorded");
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT i.loan_id, p.request_id FROM invoices i LEFT JOIN payments p ON p.loan_id=i.loan_id WHERE i.patron_id='123456' ORDER BY i.loan_id DESC";
        using var rows = command.ExecuteReader();
        var plans = new List<string>();
        while (rows.Read()) plans.Add(rows.GetString(3));
        Check(plans.Any(x => x.Contains("ix_invoices_patron_loan"))
            && !plans.Any(x => x.Contains("TEMP B-TREE")), "member lookup uses index without temporary sort");
    }

}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.Delete(path);
}

// Confirms health checks fail without recreating a missing database.
var healthPath = Path.Combine(Path.GetTempPath(), $"billing-health-{Guid.NewGuid()}.db");
try
{
    var healthStore = new InvoiceStore(healthPath);
    healthStore.CheckHealth();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.Delete(healthPath);
    try { healthStore.CheckHealth(); throw new Exception("Missing database health should fail"); }
    catch (Microsoft.Data.Sqlite.SqliteException) { }
    Check(!File.Exists(healthPath), "health does not recreate missing database");
}
finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(healthPath); }

// Checks queue limits, timeouts, and release of capacity after cancellation.
using (var gate = new BillingWorkLimiter(1, 1, TimeSpan.FromSeconds(1)))
{
    var active = await gate.EnterAsync(CancellationToken.None);
    using var cancellation = new CancellationTokenSource();
    var waiting = gate.EnterAsync(cancellation.Token).AsTask();
    Check(gate.Statistics!.CurrentQueuedCount == 1, "request waits asynchronously in bounded queue");
    try { await gate.EnterAsync(CancellationToken.None); throw new Exception("Expected queue rejection"); }
    catch (BillingException error) { Check(error.StatusCode == 503 && error.RetryAfterSeconds == 1, "full queue returns retryable 503"); }
    cancellation.Cancel();
    try { await waiting; throw new Exception("Expected cancelled wait"); }
    catch (OperationCanceledException) { }
    Check(gate.Statistics!.CurrentQueuedCount == 0, "cancelled request leaves queue");
    active.Dispose();
    using var next = await gate.EnterAsync(CancellationToken.None);
    Check(next.IsAcquired, "permit reusable after cancellation");
}
using (var gate = new BillingWorkLimiter(1, 1, TimeSpan.FromMilliseconds(50)))
{
    using var active = await gate.EnterAsync(CancellationToken.None);
    try { await gate.EnterAsync(CancellationToken.None); throw new Exception("Expected wait timeout"); }
    catch (BillingException error) { Check(error.StatusCode == 503, "expired queue wait returns 503"); }
    Check(gate.Statistics!.CurrentQueuedCount == 0, "expired request leaves queue");
}
