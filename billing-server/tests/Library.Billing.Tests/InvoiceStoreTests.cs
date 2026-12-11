using Microsoft.Data.Sqlite;
using System.Text.Json;
using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public sealed class InvoiceStoreTests : IDisposable
{
    private readonly TempDatabase db = new();
    private InvoiceStore Store => db.Store;
    public void Dispose() => db.Dispose();

    [Fact]
    public void Uses_WAL_journal_mode() => Assert.Equal("wal", Store.JournalMode);

    [Fact]
    public void Keeps_full_synchronous_durability()
    {
        _ = Store;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = db.Path,
            ForeignKeys = true,
            DefaultTimeout = 2
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous=NORMAL";
        command.ExecuteNonQuery();
        connection.Close();

        Store.CreateOrGet(Invoice());

        connection.Open();
        command.CommandText = "PRAGMA synchronous";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public void Concurrent_duplicate_issue_requests_keep_one_invoice()
    {
        Parallel.For(0, 12, _ => Store.CreateOrGet(Invoice()));
        Assert.Equal(Invoice(), Store.Find(1));
        Assert.Equal(1L, db.Scalar("SELECT COUNT(*) FROM invoices"));
    }

    [Fact]
    public void Issued_amount_stays_fixed()
    {
        Store.CreateOrGet(Invoice());
        Assert.Equal(Invoice(), Store.CreateOrGet(Invoice() with { Amount = 10m }));
    }

    [Fact]
    public void Invoice_survives_a_store_restart()
    {
        Store.CreateOrGet(Invoice());
        using var restarted = new InvoiceStore(db.Path);
        Assert.Equal(Invoice(), restarted.Find(1));
    }

    [Fact]
    public void Issued_invoice_keeps_the_policy_it_was_issued_under()
    {
        Store.CreateOrGet(Invoice());
        var changed = FeePolicy.Current with { Version = "toronto-calendar-usd-v2", DailyRateCents = 75, MaximumFeeCents = 3000 };
        Assert.Equal(30m, LateFeeCalculator.Calculate(Due, Due.AddDays(100), changed).Amount);
        Assert.Equal(("toronto-calendar-usd-v1", 0.50m, 20m),
            (Store.Find(1)!.Policy, Store.Find(1)!.DailyRate, Store.Find(1)!.MaximumFee));
    }

    [Fact]
    public void Invoice_JSON_keeps_the_fee_policy_field_names()
    {
        Store.CreateOrGet(Invoice());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Store.Find(1), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.True(json.RootElement.TryGetProperty("dailyRate", out _));
        Assert.True(json.RootElement.TryGetProperty("maximumFee", out _));
        Assert.True(json.RootElement.TryGetProperty("policy", out _));
    }

    [Fact]
    public void Invoice_with_fractional_cents_is_rejected() => Rejects(400, () => Store.CreateOrGet(Invoice(2, amount: 1.005m)));

    [Theory]
    [InlineData(1, "invalid", "1.5", "USD", 400)] // request ID must be a UUID
    [InlineData(1, null, "-1", "USD", 400)]       // negative amount
    [InlineData(1, null, "1.505", "USD", 400)]    // sub-cent precision
    [InlineData(1, null, "1.5", "CAD", 400)]      // wrong currency
    [InlineData(1, null, "1", "USD", 409)]        // partial payment
    [InlineData(1, null, "2", "USD", 409)]        // overpayment
    [InlineData(999, null, "1", "USD", 404)]      // missing invoice
    public void Invalid_payment_is_rejected(int loanId, string? requestId, string amount, string currency, int status)
    {
        Store.CreateOrGet(Invoice());
        Rejects(status, () => Store.Pay(loanId, requestId ?? Key(), decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency));
        Assert.Null(Store.Details(1)!.Payment);
    }

    private Payment PaidOnce(string key)
    {
        Store.CreateOrGet(Invoice());
        Parallel.For(0, 12, _ => Store.Pay(1, key, 1.5m, "USD"));
        return Store.FindPayment(key)!;
    }

    [Fact]
    public void Same_key_concurrent_payment_is_applied_once()
    {
        var payment = PaidOnce(Key());
        Assert.Equal(1.5m, payment.Amount);
        Assert.Equal(1L, db.Scalar("SELECT COUNT(*) FROM payments"));
        Assert.Equal(0m, Store.Details(1)!.Balance);
    }

    [Fact]
    public void Retry_after_restart_and_lost_response_returns_the_original_receipt()
    {
        var key = Key();
        var paid = PaidOnce(key);
        using var restarted = new InvoiceStore(db.Path);
        Assert.Equal(paid, restarted.Pay(1, key.ToUpperInvariant(), 1.5m, "USD"));
    }

    [Fact]
    public void Same_key_with_a_different_amount_is_rejected()
    {
        var key = Key();
        PaidOnce(key);
        Rejects(409, () => Store.Pay(1, key, 2m, "USD"));
    }

    [Fact]
    public void Same_key_for_a_different_loan_is_rejected()
    {
        var key = Key();
        PaidOnce(key);
        Rejects(409, () => Store.Pay(2, key, 1.5m, "USD"));
    }

    [Fact]
    public void Paid_invoice_rejects_a_new_request_key()
    {
        PaidOnce(Key());
        Rejects(409, () => Store.Pay(1, Key(), 1.5m, "USD"));
    }

    [Fact]
    public void Different_key_concurrent_payments_have_one_winner()
    {
        Store.CreateOrGet(Invoice(2));
        int successes = 0, conflicts = 0;
        Parallel.For(0, 12, _ =>
        {
            try { Store.Pay(2, Key(), 1.5m, "USD"); Interlocked.Increment(ref successes); }
            catch (BillingException error) when (error.StatusCode == 409) { Interlocked.Increment(ref conflicts); }
        });
        Assert.Equal((1, 11), (successes, conflicts));
    }

    [Fact]
    public async Task Async_writer_queue_keeps_concurrent_payments_idempotent()
    {
        Store.CreateOrGet(Invoice(10, "654321"));
        var key = Key();
        var receipts = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
            Task.Run(() => Store.PayAsync(10, key, 1.5m, "USD", CancellationToken.None))));
        Assert.All(receipts, receipt => Assert.Equal(receipts[0], receipt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_admission_changes_nothing(bool alreadyPaid)
    {
        Store.CreateOrGet(Invoice(4));
        var existingPayment = alreadyPaid ? Store.Pay(4, Key(), 1.5m, "USD") : null;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.PayAsync(4, Key(), 1.5m, "USD", cancelled.Token));
        Assert.Equal(existingPayment, Store.Details(4)!.Payment);
    }

    [Fact]
    public void Zero_invoice_is_not_unpaid()
    {
        Store.CreateOrGet(Invoice(3, amount: 0) with { DaysOverdue = 0 });
        Assert.Equal("no_payment_required", Store.Details(3)!.Status);
    }

    [Fact]
    public void Zero_invoice_cannot_be_paid()
    {
        Store.CreateOrGet(Invoice(3, amount: 0) with { DaysOverdue = 0 });
        Rejects(400, () => Store.Pay(3, Key(), 0m, "USD"));
    }

    private string FailOnePayment()
    {
        Store.CreateOrGet(Invoice(4));
        db.Execute("CREATE TRIGGER fail_payment AFTER INSERT ON payments WHEN NEW.loan_id=4 BEGIN SELECT RAISE(ABORT, 'injected failure'); END");
        var key = Key();
        Assert.Throws<SqliteException>(() => Store.Pay(4, key, 1.5m, "USD"));
        return key;
    }

    [Fact]
    public void Failed_payment_insert_rolls_back_with_unchanged_balance()
    {
        var key = FailOnePayment();
        Assert.Null(Store.FindPayment(key));
        Assert.Equal(1.5m, Store.Details(4)!.Balance);
        Assert.DoesNotContain(Store.AuditFor(4), e => e.Action == "payment.recorded");
    }

    [Fact]
    public void Retry_after_rollback_succeeds()
    {
        var key = FailOnePayment();
        db.Execute("DROP TRIGGER fail_payment");
        Assert.Equal(1.5m, Store.Pay(4, key, 1.5m, "USD").Amount);
    }

    [Fact]
    public void WAL_reader_sees_committed_data_while_a_writer_holds_a_transaction()
    {
        Store.CreateOrGet(Invoice(3, amount: 0));
        using var connection = db.Connect();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE invoices SET amount_cents=200 WHERE loan_id=3";
        command.ExecuteNonQuery();
        Assert.Equal(0m, Store.Details(3)!.Invoice.Amount);
        transaction.Rollback();
    }

    private IReadOnlyList<InvoiceDetails> SeedListing()
    {
        foreach (var id in new[] { 1, 2, 3, 4, 5 }) Store.CreateOrGet(Invoice(id, amount: id == 3 ? 0 : 1.5m));
        Store.CreateOrGet(Invoice(6, "654321"));
        Store.Pay(1, Key(), 1.5m, "USD");
        return Store.List("123456");
    }

    [Fact]
    public void Member_listing_is_filtered_to_the_member()
    {
        Assert.Equal(5, SeedListing().Count);
        Assert.Empty(Store.List("999999"));
    }

    [Fact]
    public void Member_listing_is_newest_first() =>
        Assert.Equal(new[] { 5, 4, 3, 2, 1 }, SeedListing().Select(x => x.Invoice.LoanId));

    [Fact]
    public void Member_listing_matches_single_invoice_details()
    {
        Assert.All(SeedListing(), x => Assert.Equal(Store.Details(x.Invoice.LoanId), x));
        Assert.Null(Store.Details(999));
    }

    [Fact]
    public void Member_listing_shows_unpaid_paid_and_zero_fee_rows()
    {
        var listing = SeedListing();
        Assert.Equal(("unpaid", "no_payment_required", "paid"), (listing[0].Status, listing[2].Status, listing[^1].Status));
        Assert.Equal((1.5m, 0m), (listing[0].Balance, listing[^1].Balance));
        Assert.Null(listing[0].Payment);
        Assert.Equal(1.5m, listing[^1].Payment?.Amount);
    }

    [Fact]
    public void Member_lookup_uses_the_index_without_a_temporary_sort()
    {
        _ = Store;
        using var connection = db.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT i.loan_id, p.request_id FROM invoices i LEFT JOIN payments p ON p.loan_id=i.loan_id WHERE i.patron_id='123456' ORDER BY i.loan_id DESC";
        using var rows = command.ExecuteReader();
        var plans = new List<string>();
        while (rows.Read()) plans.Add(rows.GetString(3));
        Assert.Contains(plans, x => x.Contains("ix_invoices_patron_loan"));
        Assert.DoesNotContain(plans, x => x.Contains("TEMP B-TREE"));
    }

    [Fact]
    public void Health_check_fails_without_recreating_a_missing_database()
    {
        Store.CheckHealth();
        SqliteConnection.ClearAllPools();
        File.Delete(db.Path);
        Assert.Throws<SqliteException>(() => Store.CheckHealth());
        Assert.False(File.Exists(db.Path));
    }
}
