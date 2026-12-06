using Microsoft.Data.Sqlite;
using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public sealed class AuditTrailTests : IDisposable
{
    private readonly TempDatabase db = new();
    private InvoiceStore Store => db.Store;
    public void Dispose() => db.Dispose();

    [Fact]
    public void Issuer_is_stored_and_duplicate_issue_requests_add_one_event()
    {
        Parallel.For(0, 12, _ => Store.CreateOrGet(Invoice(), "user:7:admin"));
        Assert.Equal("user:7:admin", Store.Details(1)!.IssuedBy);
        var only = Assert.Single(Store.AuditFor(1));
        Assert.Equal(("invoice.issued", "user:7:admin"), (only.Action, only.Actor));
    }

    [Fact]
    public void Payment_retries_add_one_event()
    {
        Store.CreateOrGet(Invoice());
        var key = Key();
        Parallel.For(0, 12, _ => Store.Pay(1, key, 1.5m, "USD", "user:7:member"));
        var payment = Assert.Single(Store.AuditFor(1), e => e.Action == "payment.recorded");
        Assert.Equal((key, "user:7:member"), (payment.RequestId, payment.Actor));
    }

    [Fact]
    public void Reads_are_recorded_with_caller_and_status()
    {
        Store.CreateOrGet(Invoice());
        Store.RecordAccess([new(AuditTrail.Now(), "user:7:admin", "read /api/invoices/{loanId:int}", 1, "req-1", 200, "/api/invoices/1")]);
        var read = Store.AuditFor(1)[^1];
        Assert.Equal(("read /api/invoices/{loanId:int}", 200, "req-1"), (read.Action, read.Status, read.RequestId));
    }

    [Theory]
    [InlineData("UPDATE audit_events SET actor='someone-else'")]
    [InlineData("DELETE FROM audit_events")]
    public void Events_cannot_be_edited_or_deleted(string tamper)
    {
        Store.CreateOrGet(Invoice());
        var error = Assert.Throws<SqliteException>(() => db.Execute(tamper));
        Assert.Contains("append-only", error.Message);
        Assert.Single(Store.AuditFor(1));
    }

    [Theory]
    [InlineData("user:7:admin", "user:7:admin")]
    [InlineData("service:library", "service:library")]
    [InlineData("user:7:root", AuditTrail.Unidentified)]
    [InlineData("user:7:admin\nforged", AuditTrail.Unidentified)]
    [InlineData(null, AuditTrail.Unidentified)]
    public void Only_well_formed_actor_names_are_recorded(string? supplied, string expected) =>
        Assert.Equal(expected, AuditTrail.NormalizeActor(supplied));
}
