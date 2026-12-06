// Stores and retrieves invoices and simulated payments in SQLite.
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json.Serialization;
namespace Library.Billing;

public sealed record FeePolicy(string Version, int DailyRateCents, int MaximumFeeCents, string Currency)
{
    public static FeePolicy Current { get; } = new("toronto-calendar-usd-v1", 50, 2000, "USD");
}

// Represents an invoice, its payment, balance, and status.
public record Invoice(int LoanId, string PatronId, string DueDate, string ReturnedDate,
    int DaysOverdue, decimal Amount, string Currency,
    [property: JsonIgnore] string PolicyVersion,
    [property: JsonIgnore] int DailyRateCents,
    [property: JsonIgnore] int MaximumFeeCents)
{
    public Invoice(int loanId, string patronId, string dueDate, string returnedDate,
        int daysOverdue, decimal amount, string currency)
        : this(loanId, patronId, dueDate, returnedDate, daysOverdue, amount, currency,
            FeePolicy.Current.Version, FeePolicy.Current.DailyRateCents,
            FeePolicy.Current.MaximumFeeCents) { }

    public decimal DailyRate => DailyRateCents / 100m;
    public decimal MaximumFee => MaximumFeeCents / 100m;
    public string Policy => PolicyVersion;
}

public record Payment(string RequestId, int LoanId, decimal Amount, string Currency, string PaidAt);
public record InvoiceDetails(Invoice Invoice, Payment? Payment, string IssuedAt, string IssuedBy = "legacy")
{
    public decimal Balance => Payment is null ? Invoice.Amount : 0m;
    public string Status => Invoice.Amount == 0 ? "no_payment_required" : Payment is null ? "unpaid" : "paid";
}
// Carries a business error's status code and message.
public sealed class BillingException(int statusCode, string message, int? retryAfterSeconds = null) : Exception(message)
{
    public int StatusCode => statusCode;
    public int? RetryAfterSeconds => retryAfterSeconds;
}

public sealed class InvoiceStore : IDisposable
{
    private const int CurrentSchemaVersion = 3;
    private readonly string connectionString;
    private readonly BillingWorkLimiter writes = new(1, 256, TimeSpan.FromSeconds(2));
    public string SqliteVersion { get; }
    public string JournalMode { get; }
    public long QueuedWrites => writes.Statistics?.CurrentQueuedCount ?? 0;
    public void Dispose() => writes.Dispose();
    // Checks database health without creating a missing file.
    public void CheckHealth()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString)
        { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT loan_id FROM invoices LIMIT 1";
        command.CommandTimeout = 2;
        command.ExecuteScalar();
    }
    // Prepares the database and tables. Unique constraints prevent duplicate invoices and payments.
    public InvoiceStore(string path)
    {
        connectionString = new SqliteConnectionStringBuilder
        { DataSource = path, ForeignKeys = true, DefaultTimeout = 2 }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        SqliteVersion = (string)command.ExecuteScalar()!;
        // WAL reduces conflicts between reads and writes; writes remain serialized.
        command.CommandText = "PRAGMA journal_mode=WAL";
        JournalMode = (string)command.ExecuteScalar()!;
        if (JournalMode != "wal") throw new InvalidOperationException("Billing requires WAL journal mode.");
        InitializeSchema(connection);
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
            throw new InvalidOperationException($"Database schema version {version} is newer than supported version {CurrentSchemaVersion}.");

        // Schema creation is idempotent and also completes partially initialized databases.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS invoices (
              loan_id INTEGER PRIMARY KEY, patron_id TEXT NOT NULL,
              due_date TEXT NOT NULL, returned_date TEXT NOT NULL,
              days_overdue INTEGER NOT NULL, amount_cents INTEGER NOT NULL,
              currency TEXT NOT NULL, issued_at TEXT NOT NULL DEFAULT '');
            CREATE INDEX IF NOT EXISTS ix_invoices_patron_loan ON invoices(patron_id, loan_id DESC);
            CREATE TABLE IF NOT EXISTS payments (
              request_id TEXT PRIMARY KEY, loan_id INTEGER NOT NULL UNIQUE,
              amount_cents INTEGER NOT NULL CHECK(amount_cents > 0),
              currency TEXT NOT NULL, paid_at TEXT NOT NULL,
              FOREIGN KEY(loan_id) REFERENCES invoices(loan_id));
            """;
        command.ExecuteNonQuery();

        // Repair databases created before issued_at was added, then record them as schema v1.
        command.CommandText = "PRAGMA table_info(invoices)";
        var hasIssuedAt = false;
        using (var columns = command.ExecuteReader())
            while (columns.Read())
                if (columns.GetString(1) == "issued_at") hasIssuedAt = true;
        if (!hasIssuedAt)
        {
            command.CommandText = "ALTER TABLE invoices ADD COLUMN issued_at TEXT NOT NULL DEFAULT ''";
            command.ExecuteNonQuery();
        }
        command.CommandText = "UPDATE invoices SET issued_at = substr(returned_date,1,10) || 'T00:00:00Z' WHERE issued_at = ''";
        command.ExecuteNonQuery();

        if (version == 0)
        {
            version = 1; // Existing databases without user_version are the current v1 schema.
            command.CommandText = $"PRAGMA user_version={version}";
            command.ExecuteNonQuery();
        }

        while (version < CurrentSchemaVersion)
        {
            version++;
            ApplyMigration(command, version);
            command.CommandText = $"PRAGMA user_version={version}";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void ApplyMigration(SqliteCommand command, int version)
    {
        if (version == 2)
        {
            command.CommandText = """
                ALTER TABLE invoices ADD COLUMN policy_version TEXT NOT NULL DEFAULT 'toronto-calendar-usd-v1';
                ALTER TABLE invoices ADD COLUMN daily_rate_cents INTEGER NOT NULL DEFAULT 50;
                ALTER TABLE invoices ADD COLUMN max_fee_cents INTEGER NOT NULL DEFAULT 2000;
                UPDATE invoices SET policy_version='toronto-calendar-usd-v1', daily_rate_cents=50, max_fee_cents=2000;
                """;
            command.ExecuteNonQuery();
            return;
        }
        if (version == 3)
        {
            // Invoices issued before v3 have no recorded issuer.
            command.CommandText = "ALTER TABLE invoices ADD COLUMN issued_by TEXT NOT NULL DEFAULT 'legacy';"
                + AuditTrail.Schema;
            command.ExecuteNonQuery();
            return;
        }
        throw new InvalidOperationException($"No migration is defined for schema version {version}.");
    }

    // Opens a database connection and enables foreign-key checks.
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Keep disk synchronization enabled when confirming payments.
            command.CommandText = "PRAGMA synchronous=FULL";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    // Looks up an invoice by loan ID.
    public Invoice? Find(int loanId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT loan_id, patron_id, due_date, returned_date, days_overdue, amount_cents, currency,
                   policy_version, daily_rate_cents, max_fee_cents
            FROM invoices WHERE loan_id = $id
            """;
        command.Parameters.AddWithValue("$id", loanId);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt32(0), row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetInt32(4), row.GetInt64(5) / 100m, row.GetString(6),
            row.GetString(7), row.GetInt32(8), row.GetInt32(9)) : null;
    }

    // Saves an invoice without replacing an existing one when duplicate requests arrive.
    public Invoice CreateOrGet(Invoice invoice, string actor = AuditTrail.System)
    {
        if (invoice.Amount < 0 || invoice.Amount > invoice.MaximumFee || invoice.Amount * 100 != decimal.Truncate(invoice.Amount * 100)
            || invoice.DailyRateCents < 0 || invoice.MaximumFeeCents < 0 || string.IsNullOrWhiteSpace(invoice.PolicyVersion)
            || string.IsNullOrWhiteSpace(invoice.Currency))
            throw new BillingException(400, "Invalid invoice amount.");
        using var connection = Open();
        // The invoice and its audit event commit together or not at all.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO invoices (loan_id,patron_id,due_date,returned_date,days_overdue,amount_cents,currency,issued_at,
                                  policy_version,daily_rate_cents,max_fee_cents,issued_by)
            VALUES ($id,$patron,$due,$returned,$days,$cents,$currency,$issued,$policy,$rate,$maximum,$actor)
            ON CONFLICT(loan_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", invoice.LoanId);
        command.Parameters.AddWithValue("$patron", invoice.PatronId);
        command.Parameters.AddWithValue("$due", invoice.DueDate);
        command.Parameters.AddWithValue("$returned", invoice.ReturnedDate);
        command.Parameters.AddWithValue("$days", invoice.DaysOverdue);
        command.Parameters.AddWithValue("$cents", checked((long)(invoice.Amount * 100m)));
        command.Parameters.AddWithValue("$currency", invoice.Currency);
        command.Parameters.AddWithValue("$issued", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$policy", invoice.PolicyVersion);
        command.Parameters.AddWithValue("$rate", invoice.DailyRateCents);
        command.Parameters.AddWithValue("$maximum", invoice.MaximumFeeCents);
        command.Parameters.AddWithValue("$actor", actor);
        if (command.ExecuteNonQuery() == 1)
            AuditTrail.Append(connection, transaction, actor, "invoice.issued", invoice.LoanId, null, null,
                $"amount_cents={checked((long)(invoice.Amount * 100m))} currency={invoice.Currency} policy={invoice.PolicyVersion}");
        transaction.Commit();
        return Find(invoice.LoanId)!;
    }

    // Reads invoices and payments in one query, including unpaid invoices.
    private const string DetailsSql = """
        SELECT i.loan_id, i.patron_id, i.due_date, i.returned_date,
               i.days_overdue, i.amount_cents, i.currency, i.issued_at,
               i.policy_version, i.daily_rate_cents, i.max_fee_cents,
               p.request_id, p.loan_id, p.amount_cents, p.currency, p.paid_at, i.issued_by
        FROM invoices AS i LEFT JOIN payments AS p ON p.loan_id = i.loan_id
        """;

    private static InvoiceDetails ReadDetails(SqliteDataReader row) => new(
        new(row.GetInt32(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetInt32(4), row.GetInt64(5) / 100m, row.GetString(6),
            row.GetString(8), row.GetInt32(9), row.GetInt32(10)),
        row.IsDBNull(11) ? null : new(row.GetString(11), row.GetInt32(12),
            row.GetInt64(13) / 100m, row.GetString(14), row.GetString(15)),
        row.GetString(7), row.GetString(16));

    public InvoiceDetails? Details(int loanId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = DetailsSql + " WHERE i.loan_id=$id";
        command.Parameters.AddWithValue("$id", loanId);
        using var row = command.ExecuteReader();
        return row.Read() ? ReadDetails(row) : null;
    }

    // Uses the member index to load the list without querying the database for each item.
    public IReadOnlyList<InvoiceDetails> List(string patronId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = DetailsSql + " WHERE i.patron_id=$patron ORDER BY i.loan_id DESC";
        command.Parameters.AddWithValue("$patron", patronId);
        using var rows = command.ExecuteReader();
        var result = new List<InvoiceDetails>();
        while (rows.Read()) result.Add(ReadDetails(rows));
        return result;
    }

    // Stable export order makes repeated exports easy to compare and de-duplicate.
    public IReadOnlyList<InvoiceDetails> ListAll()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = DetailsSql + " ORDER BY i.loan_id";
        using var rows = command.ExecuteReader();
        var result = new List<InvoiceDetails>();
        while (rows.Read()) result.Add(ReadDetails(rows));
        return result;
    }

    // Converts a database payment row to the application model.
    private static Payment ReadPayment(SqliteDataReader row) =>
        new(row.GetString(0), row.GetInt32(1), row.GetInt64(2) / 100m, row.GetString(3), row.GetString(4));

    // Looks up a payment by request ID so a client can check after a missing response.
    public Payment? FindPayment(string requestId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT request_id, loan_id, amount_cents, currency, paid_at
            FROM payments WHERE request_id=$request
            """;
        command.Parameters.AddWithValue("$request", requestId);
        using var row = command.ExecuteReader();
        return row.Read() ? ReadPayment(row) : null;
    }

    // Queues in-process writes asynchronously, then keeps each write brief.
    public async Task<Payment> PayAsync(int loanId, string? requestId, decimal amount,
        string? currency, CancellationToken cancellation, string actor = AuditTrail.System)
    {
        using var lease = await writes.EnterAsync(cancellation);
        return Pay(loanId, requestId, amount, currency, actor);
    }

    public async Task<Invoice> CreateOrGetAsync(Invoice invoice, CancellationToken cancellation,
        string actor = AuditTrail.System)
    {
        using var lease = await writes.EnterAsync(cancellation);
        return CreateOrGet(invoice, actor);
    }

    // Records who read billing records, several reads per transaction.
    public void RecordAccess(IReadOnlyList<AccessEntry> entries)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var e in entries)
            AuditTrail.Append(connection, transaction, e.Actor, e.Action, e.LoanId, e.RequestId, e.Status, e.Detail, e.OccurredAt);
        transaction.Commit();
    }

    public IReadOnlyList<AuditEvent> AuditFor(int loanId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id, occurred_at, actor, action, loan_id, request_id, status, detail
            FROM audit_events WHERE loan_id=$id ORDER BY event_id
            """;
        command.Parameters.AddWithValue("$id", loanId);
        using var rows = command.ExecuteReader();
        var result = new List<AuditEvent>();
        while (rows.Read())
            result.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.IsDBNull(4) ? null : rows.GetInt32(4), rows.IsDBNull(5) ? null : rows.GetString(5),
                rows.IsDBNull(6) ? null : rows.GetInt32(6), rows.IsDBNull(7) ? null : rows.GetString(7)));
        return result;
    }

    // Validates the request and idempotency key, then records a simulated payment.
    public Payment Pay(int loanId, string? requestId, decimal amount, string? currency,
        string actor = AuditTrail.System)
    {
        if (!Guid.TryParseExact(requestId, "D", out var key) || key == Guid.Empty)
            throw new BillingException(400, "Request ID must be a non-empty UUID.");
        requestId = key.ToString("D");
        if (amount <= 0 || amount * 100 != decimal.Truncate(amount * 100))
            throw new BillingException(400, "Use a positive amount with at most two decimal places.");
        using var connection = Open();
        // Checks and saves within one transaction to prevent concurrent payments.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Returns the original receipt when the same request is retried.
        command.CommandText = """
            SELECT request_id, loan_id, amount_cents, currency, paid_at
            FROM payments WHERE request_id=$request
            """;
        command.Parameters.AddWithValue("$request", requestId);
        using (var row = command.ExecuteReader())
        {
            if (row.Read())
            {
                var existing = ReadPayment(row);
                if (existing.LoanId != loanId || existing.Amount != amount || existing.Currency != currency)
                    throw new BillingException(409, "Request ID was already used for a different payment.");
                return existing;
            }
        }
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", loanId);
        command.CommandText = """
            SELECT amount_cents, currency, max_fee_cents
            FROM invoices WHERE loan_id=$id
            """;
        using var invoiceRow = command.ExecuteReader();
        if (!invoiceRow.Read()) throw new BillingException(404, "Invoice not found.");
        var invoiceAmountCents = invoiceRow.GetInt64(0);
        var invoiceCurrency = invoiceRow.GetString(1);
        var maximumFeeCents = invoiceRow.GetInt32(2);
        invoiceRow.Close();
        if (amount * 100 > maximumFeeCents || currency != invoiceCurrency)
            throw new BillingException(400, "Payment must use the invoice currency and stay within its fee policy.");

        if (invoiceAmountCents != (long)(amount * 100))
            throw new BillingException(409, "Pay the exact outstanding amount. Partial payments are not supported.");
        command.CommandText = "SELECT COUNT(*) FROM payments WHERE loan_id=$id";
        if ((long)command.ExecuteScalar()! != 0)
            throw new BillingException(409, "Invoice is already paid. Refresh its status.");
        var payment = new Payment(requestId, loanId, amount, currency, DateTimeOffset.UtcNow.ToString("O"));
        command.CommandText = """
            INSERT INTO payments (request_id, loan_id, amount_cents, currency, paid_at)
            VALUES ($request,$id,$cents,$currency,$at)
            """;
        command.Parameters.AddWithValue("$request", requestId);
        command.Parameters.AddWithValue("$cents", (long)(amount * 100));
        command.Parameters.AddWithValue("$currency", currency);
        command.Parameters.AddWithValue("$at", payment.PaidAt);
        command.ExecuteNonQuery();
        AuditTrail.Append(connection, transaction, actor, "payment.recorded", loanId, requestId, null,
            $"amount_cents={(long)(amount * 100)} currency={currency}");
        // Commits the payment and its audit event; any earlier failure rolls back both.
        transaction.Commit();
        return payment;
    }
}
