using Microsoft.Data.Sqlite;
using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public sealed class AdjustmentTests : IDisposable
{
    private readonly TempDatabase db = new();
    private InvoiceStore Store => db.Store;
    public void Dispose() => db.Dispose();

    private static AdjustmentRequest Adj(string kind, decimal amount, string? id = null) =>
        new(id ?? Key(), kind, amount, "USD", "Billing correction");

    private void PartlyWaived()
    {
        Store.CreateOrGet(Invoice(20));
        Store.Adjust(20, Adj("waiver", 0.50m), "user:7:admin");
    }

    [Fact]
    public void Partial_waiver_lowers_the_balance_and_keeps_the_original_amount()
    {
        PartlyWaived();
        Assert.Equal((1.00m, "unpaid", 1.50m), (Store.Details(20)!.Balance, Store.Details(20)!.Status, Store.Find(20)!.Amount));
    }

    [Fact]
    public void Payment_must_match_the_balance_after_a_waiver()
    {
        PartlyWaived();
        Rejects(409, () => Store.Pay(20, Key(), 1.5m, "USD"));
        Store.Pay(20, Key(), 1.0m, "USD");
        Assert.Equal((0m, "paid"), (Store.Details(20)!.Balance, Store.Details(20)!.Status));
    }

    [Fact]
    public void Paid_invoice_cannot_be_waived_or_voided()
    {
        Store.CreateOrGet(Invoice(20));
        Store.Pay(20, Key(), 1.5m, "USD");
        Rejects(409, () => Store.Adjust(20, Adj("waiver", 0.10m)));
        Rejects(409, () => Store.Adjust(20, Adj("void", 1.50m)));
    }

    private Payment Paid()
    {
        Store.CreateOrGet(Invoice(20));
        return Store.Pay(20, Key(), 1.5m, "USD");
    }

    [Fact]
    public void Partial_refund_keeps_the_payment_record_and_balance()
    {
        var payment = Paid();
        Store.Adjust(20, Adj("refund", 0.40m), "user:7:admin");
        var details = Store.Details(20)!;
        Assert.Equal((0m, 0.40m, "partially_refunded"), (details.Balance, details.Refunded, details.Status));
        Assert.Equal(payment, Store.FindPayment(payment.RequestId));
    }

    [Fact]
    public void Refund_cannot_exceed_the_amount_paid()
    {
        Paid();
        Rejects(409, () => Store.Adjust(20, Adj("refund", 1.51m)));
    }

    [Fact]
    public void Refunds_together_cannot_exceed_the_amount_paid()
    {
        Paid();
        Store.Adjust(20, Adj("refund", 0.40m));
        Rejects(409, () => Store.Adjust(20, Adj("refund", 1.11m)));
    }

    [Fact]
    public void Refund_retry_with_the_same_ID_returns_the_original()
    {
        Paid();
        var id = Key();
        var refund = Store.Adjust(20, Adj("refund", 0.40m, id));
        Assert.Equal(refund, Store.Adjust(20, Adj("refund", 0.40m, id.ToUpperInvariant())));
        Assert.Single(Store.Details(20)!.Adjustments);
    }

    [Fact]
    public void Same_adjustment_ID_with_a_different_amount_is_rejected()
    {
        Paid();
        var id = Key();
        Store.Adjust(20, Adj("refund", 0.40m, id));
        Rejects(409, () => Store.Adjust(20, Adj("refund", 0.60m, id)));
    }

    [Fact]
    public void Full_refund_is_shown_as_refunded_and_each_refund_is_audited()
    {
        Paid();
        Store.Adjust(20, Adj("refund", 0.40m));
        Store.Adjust(20, Adj("refund", 1.10m));
        Assert.Equal("refunded", Store.Details(20)!.Status);
        Assert.Equal(2, Store.AuditFor(20).Count(e => e.Action == "adjustment.refund"));
    }

    [Fact]
    public void Void_must_cancel_the_full_outstanding_amount()
    {
        Store.CreateOrGet(Invoice(21));
        Rejects(409, () => Store.Adjust(21, Adj("void", 1.00m)));
    }

    [Fact]
    public void Unpaid_invoice_cannot_be_refunded()
    {
        Store.CreateOrGet(Invoice(21));
        Rejects(409, () => Store.Adjust(21, Adj("refund", 1.00m)));
    }

    private void Voided()
    {
        Store.CreateOrGet(Invoice(21));
        Store.Adjust(21, Adj("void", 1.50m));
    }

    [Fact]
    public void Void_cancels_the_invoice()
    {
        Voided();
        Assert.Equal((0m, "void"), (Store.Details(21)!.Balance, Store.Details(21)!.Status));
    }

    [Fact]
    public void Void_invoice_cannot_be_paid()
    {
        Voided();
        Rejects(409, () => Store.Pay(21, Key(), 1.5m, "USD"));
    }

    [Fact]
    public void Void_invoice_takes_no_further_adjustments()
    {
        Voided();
        Rejects(409, () => Store.Adjust(21, Adj("waiver", 0.10m)));
    }

    [Fact]
    public void Fully_waived_invoice_needs_no_payment()
    {
        Store.CreateOrGet(Invoice(22));
        Store.Adjust(22, Adj("waiver", 1.50m));
        Assert.Equal("waived", Store.Details(22)!.Status);
    }

    [Fact]
    public void Fully_waived_invoice_cannot_be_paid()
    {
        Store.CreateOrGet(Invoice(22));
        Store.Adjust(22, Adj("waiver", 1.50m));
        Rejects(409, () => Store.Pay(22, Key(), 1.5m, "USD"));
    }

    [Theory]
    [InlineData(22, null, "credit", "0.10", "USD", "Billing correction", 400)]       // unknown kind
    [InlineData(22, null, "waiver", "0.105", "USD", "Billing correction", 400)]      // sub-cent amount
    [InlineData(22, null, "waiver", "-1", "USD", "Billing correction", 400)]         // negative amount
    [InlineData(22, null, "waiver", "0.10", "USD", "  ", 400)]                       // missing reason
    [InlineData(22, "not-a-uuid", "waiver", "0.10", "USD", "Billing correction", 400)] // bad key
    [InlineData(22, null, "waiver", "0.10", "CAD", "Billing correction", 400)]       // wrong currency
    [InlineData(999, null, "waiver", "0.10", "USD", "Billing correction", 404)]      // missing invoice
    [InlineData(22, null, "waiver", "1.51", "USD", "Billing correction", 409)]       // more than owed
    public void Invalid_adjustment_is_rejected(int loanId, string? id, string kind, string amount,
        string currency, string reason, int status)
    {
        Store.CreateOrGet(Invoice(22));
        Rejects(status, () => Store.Adjust(loanId, new(id ?? Key(), kind,
            decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency, reason)));
        Assert.Empty(Store.Details(22)!.Adjustments);
    }

    [Fact]
    public void Concurrent_voids_have_one_winner()
    {
        Store.CreateOrGet(Invoice(23));
        int voids = 0, conflicts = 0;
        Parallel.For(0, 8, _ =>
        {
            try { Store.Adjust(23, Adj("void", 1.5m)); Interlocked.Increment(ref voids); }
            catch (BillingException error) when (error.StatusCode == 409) { Interlocked.Increment(ref conflicts); }
        });
        Assert.Equal((1, 7), (voids, conflicts));
    }

    [Theory]
    [InlineData("UPDATE adjustments SET amount_cents=1")]
    [InlineData("DELETE FROM adjustments")]
    [InlineData("UPDATE payments SET amount_cents=1")]
    [InlineData("DELETE FROM payments")]
    public void Payments_and_adjustments_cannot_be_edited_or_deleted(string tamper)
    {
        Paid();
        Store.Adjust(20, Adj("refund", 0.5m));
        var error = Assert.Throws<SqliteException>(() => db.Execute(tamper));
        Assert.Contains("append-only", error.Message);
    }
}
