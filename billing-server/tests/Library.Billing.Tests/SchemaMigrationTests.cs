using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public class SchemaMigrationTests
{
    private static readonly Invoice LegacyInvoice = new(900, "987654", "2026-11-20", "2026-11-23", 3, 1.50m, "USD");

    private static Payment CreateLegacyDatabase(TempDatabase db)
    {
        var legacyPayment = new Payment(Key(), 900, 1.50m, "USD", "2026-11-23T17:00:00Z");
        using var connection = db.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE invoices (
              loan_id INTEGER PRIMARY KEY, patron_id TEXT NOT NULL,
              due_date TEXT NOT NULL, returned_date TEXT NOT NULL,
              days_overdue INTEGER NOT NULL, amount_cents INTEGER NOT NULL,
              currency TEXT NOT NULL, issued_at TEXT NOT NULL DEFAULT '');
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
        Assert.Equal(0L, command.ExecuteScalar());
        return legacyPayment;
    }

    [Fact]
    public void Versionless_database_keeps_its_invoice_and_payment()
    {
        using var db = new TempDatabase();
        var payment = CreateLegacyDatabase(db);
        Assert.Equal(LegacyInvoice, db.Store.Find(900));
        Assert.Equal(payment, db.Store.FindPayment(payment.RequestId));
    }

    [Fact]
    public void Versionless_database_invoices_receive_the_v1_fee_policy()
    {
        using var db = new TempDatabase();
        CreateLegacyDatabase(db);
        var invoice = db.Store.Find(900)!;
        Assert.Equal(("toronto-calendar-usd-v1", 0.50m, 20m), (invoice.Policy, invoice.DailyRate, invoice.MaximumFee));
    }

    [Fact]
    public void Versionless_database_invoices_are_marked_as_having_no_recorded_issuer()
    {
        using var db = new TempDatabase();
        CreateLegacyDatabase(db);
        Assert.Equal("legacy", db.Store.Details(900)!.IssuedBy);
        Assert.Empty(db.Store.AuditFor(900));
    }

    [Fact]
    public void Versionless_database_migrates_through_every_schema_version()
    {
        using var db = new TempDatabase();
        CreateLegacyDatabase(db);
        _ = db.Store;
        Assert.Equal(4L, db.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void Refuses_a_database_from_a_newer_release()
    {
        using var db = new TempDatabase();
        db.Execute("PRAGMA user_version=99");
        Assert.Throws<InvalidOperationException>(() => db.Store);
    }
}
