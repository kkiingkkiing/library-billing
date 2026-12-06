// 청구서와 모의 납부를 SQLite에 저장하고 조회합니다.
using Microsoft.Data.Sqlite;
using System.Globalization;
namespace Library.Billing;

// 청구서, 납부 내역, 잔액과 상태를 담는 자료형입니다.
public record Invoice(int LoanId, string PatronId, string DueDate, string ReturnedDate,
    int DaysOverdue, decimal Amount, string Currency)
{
    public decimal DailyRate => 0.50m;
    public decimal MaximumFee => 20m;
    public string Policy => "toronto-calendar-usd-v1";
}

public record Payment(string RequestId, int LoanId, decimal Amount, string Currency, string PaidAt);
public record InvoiceDetails(Invoice Invoice, Payment? Payment, string IssuedAt)
{
    public decimal Balance => Payment is null ? Invoice.Amount : 0m;
    public string Status => Invoice.Amount == 0 ? "no_payment_required" : Payment is null ? "unpaid" : "paid";
}
// 업무 오류의 상태 코드와 메시지를 전달합니다.
public sealed class BillingException(int statusCode, string message, int? retryAfterSeconds = null) : Exception(message)
{
    public int StatusCode => statusCode;
    public int? RetryAfterSeconds => retryAfterSeconds;
}

public sealed class InvoiceStore : IDisposable
{
    private readonly string connectionString;
    private readonly BillingWorkLimiter writes = new(1, 256, TimeSpan.FromSeconds(2));
    public string SqliteVersion { get; }
    public string JournalMode { get; }
    public long QueuedWrites => writes.Statistics?.CurrentQueuedCount ?? 0;
    public void Dispose() => writes.Dispose();
    // DB 상태 점검입니다. 파일이 없어도 새 DB를 만들지 않습니다.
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
    // DB와 테이블을 준비합니다. 고유 제약으로 중복 청구와 중복 납부를 막습니다.
    public InvoiceStore(string path)
    {
        connectionString = new SqliteConnectionStringBuilder
        { DataSource = path, ForeignKeys = true, DefaultTimeout = 2 }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        SqliteVersion = (string)command.ExecuteScalar()!;
        // WAL은 조회와 쓰기의 충돌을 줄입니다. 쓰기는 여전히 한 번에 하나입니다.
        command.CommandText = "PRAGMA journal_mode=WAL";
        JournalMode = (string)command.ExecuteScalar()!;
        if (JournalMode != "wal") throw new InvalidOperationException("Billing requires WAL journal mode.");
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
        // 이전 DB에는 확정 시각이 없으므로 반납 날짜 자정 UTC를 기준값으로 둡니다.
        command.CommandText = "UPDATE invoices SET issued_at = substr(returned_date,1,10) || 'T00:00:00Z' WHERE issued_at = ''";
        command.ExecuteNonQuery();
    }

    // 업무용 DB 연결을 열고 외래 키 검사를 활성화합니다.
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // 성능을 위해 납부 확정의 디스크 동기화를 생략하지 않습니다.
            command.CommandText = "PRAGMA synchronous=FULL";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    // 대출 ID로 청구서를 조회합니다.
    public Invoice? Find(int loanId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM invoices WHERE loan_id = $id";
        command.Parameters.AddWithValue("$id", loanId);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt32(0), row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetInt32(4), row.GetInt64(5) / 100m, row.GetString(6)) : null;
    }

    // 청구서를 저장합니다. 동시에 같은 요청이 와도 기존 청구서를 덮어쓰지 않습니다.
    public Invoice CreateOrGet(Invoice invoice)
    {
        if (invoice.Amount < 0 || invoice.Amount > 20 || invoice.Amount * 100 != decimal.Truncate(invoice.Amount * 100))
            throw new BillingException(400, "Invalid invoice amount.");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO invoices (loan_id,patron_id,due_date,returned_date,days_overdue,amount_cents,currency,issued_at)
            VALUES ($id,$patron,$due,$returned,$days,$cents,$currency,$issued)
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
        command.ExecuteNonQuery();
        return Find(invoice.LoanId)!;
    }

    // 한 번의 조회로 청구서와 납부를 함께 읽습니다. 미납 청구서도 유지합니다.
    private const string DetailsSql = """
        SELECT i.loan_id, i.patron_id, i.due_date, i.returned_date,
               i.days_overdue, i.amount_cents, i.currency, i.issued_at,
               p.request_id, p.loan_id, p.amount_cents, p.currency, p.paid_at
        FROM invoices AS i LEFT JOIN payments AS p ON p.loan_id = i.loan_id
        """;

    private static InvoiceDetails ReadDetails(SqliteDataReader row) => new(
        new(row.GetInt32(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetInt32(4), row.GetInt64(5) / 100m, row.GetString(6)),
        row.IsDBNull(8) ? null : new(row.GetString(8), row.GetInt32(9),
            row.GetInt64(10) / 100m, row.GetString(11), row.GetString(12)),
        row.GetString(7));

    public InvoiceDetails? Details(int loanId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = DetailsSql + " WHERE i.loan_id=$id";
        command.Parameters.AddWithValue("$id", loanId);
        using var row = command.ExecuteReader();
        return row.Read() ? ReadDetails(row) : null;
    }

    // 회원 인덱스로 목록을 찾고, 항목마다 다시 DB를 조회하지 않습니다.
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

    // DB의 납부 기록을 코드에서 사용할 자료형으로 변환합니다.
    private static Payment ReadPayment(SqliteDataReader row) =>
        new(row.GetString(0), row.GetInt32(1), row.GetInt64(2) / 100m, row.GetString(3), row.GetString(4));

    // 요청 ID로 납부 결과를 확인합니다. 응답을 받지 못했을 때 재확인할 수 있습니다.
    public Payment? FindPayment(string requestId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM payments WHERE request_id=$request";
        command.Parameters.AddWithValue("$request", requestId);
        using var row = command.ExecuteReader();
        return row.Read() ? ReadPayment(row) : null;
    }

    // 프로세스 안의 쓰기는 비동기로 순서를 기다린 후 짧게 실행합니다.
    public async Task<Payment> PayAsync(int loanId, string? requestId, decimal amount,
        string? currency, CancellationToken cancellation)
    {
        using var lease = await writes.EnterAsync(cancellation);
        return Pay(loanId, requestId, amount, currency);
    }

    public async Task<Invoice> CreateOrGetAsync(Invoice invoice, CancellationToken cancellation)
    {
        using var lease = await writes.EnterAsync(cancellation);
        return CreateOrGet(invoice);
    }

    // 입력과 중복 여부를 확인한 뒤 모의 납부를 기록합니다. 실제 결제는 아닙니다.
    public Payment Pay(int loanId, string? requestId, decimal amount, string? currency)
    {
        if (!Guid.TryParseExact(requestId, "D", out var key) || key == Guid.Empty)
            throw new BillingException(400, "Request ID must be a non-empty UUID.");
        requestId = key.ToString("D");
        if (amount <= 0 || amount > 20 || amount * 100 != decimal.Truncate(amount * 100) || currency != "USD")
            throw new BillingException(400, "Use a positive USD amount with at most two decimal places.");
        using var connection = Open();
        // 확인과 저장을 하나의 트랜잭션으로 처리해 동시 납부를 막습니다.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 같은 요청의 재시도라면 새로 저장하지 않고 기존 영수증을 반환합니다.
        command.CommandText = "SELECT * FROM payments WHERE request_id=$request";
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
        command.CommandText = "SELECT amount_cents FROM invoices WHERE loan_id=$id";
        var storedAmount = command.ExecuteScalar();
        if (storedAmount is null) throw new BillingException(404, "Invoice not found.");
        if ((long)storedAmount != (long)(amount * 100))
            throw new BillingException(409, "Pay the exact outstanding amount. Partial payments are not supported.");
        command.CommandText = "SELECT COUNT(*) FROM payments WHERE loan_id=$id";
        if ((long)command.ExecuteScalar()! != 0)
            throw new BillingException(409, "Invoice is already paid. Refresh its status.");
        var payment = new Payment(requestId, loanId, amount, currency, DateTimeOffset.UtcNow.ToString("O"));
        command.CommandText = "INSERT INTO payments VALUES($request,$id,$cents,$currency,$at)";
        command.Parameters.AddWithValue("$request", requestId);
        command.Parameters.AddWithValue("$cents", (long)(amount * 100));
        command.Parameters.AddWithValue("$currency", currency);
        command.Parameters.AddWithValue("$at", payment.PaidAt);
        command.ExecuteNonQuery();
        // 납부를 확정합니다. 확정 전에 실패하면 변경은 롤백됩니다.
        transaction.Commit();
        return payment;
    }
}
