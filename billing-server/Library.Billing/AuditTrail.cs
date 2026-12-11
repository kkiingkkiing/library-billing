// Append-only audit events for billing writes and reads of billing records.
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Library.Billing;

public sealed record AccessEntry(string OccurredAt, string Actor, string Action,
    int? LoanId, string? RequestId, int Status, string? Detail);

public sealed record AuditEvent(long EventId, string OccurredAt, string Actor, string Action,
    int? LoanId, string? RequestId, int? Status, string? Detail);

public static partial class AuditTrail
{
    public const string System = "system";
    public const string Unidentified = "service:unidentified";

    // The library server names the signed-in user; only callers holding the service token reach the API.
    [GeneratedRegex(@"\A(user:[0-9]{1,10}:(member|admin)|service:[a-z-]{1,32}|local-admin-page|system)\z")]
    private static partial Regex ActorPattern();

    public static string NormalizeActor(string? supplied) =>
        supplied is not null && ActorPattern().IsMatch(supplied) ? supplied : Unidentified;

    public static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS audit_events (
          event_id INTEGER PRIMARY KEY AUTOINCREMENT,
          occurred_at TEXT NOT NULL, actor TEXT NOT NULL, action TEXT NOT NULL,
          loan_id INTEGER, request_id TEXT, status INTEGER, detail TEXT);
        CREATE INDEX IF NOT EXISTS ix_audit_events_loan ON audit_events(loan_id, event_id);
        CREATE TRIGGER IF NOT EXISTS audit_events_no_update BEFORE UPDATE ON audit_events
          BEGIN SELECT RAISE(ABORT, 'audit events are append-only'); END;
        CREATE TRIGGER IF NOT EXISTS audit_events_no_delete BEFORE DELETE ON audit_events
          BEGIN SELECT RAISE(ABORT, 'audit events are append-only'); END;
        """;

    // Writes one event on the caller's connection so it commits or rolls back with the change it records.
    internal static void Append(SqliteConnection connection, SqliteTransaction? transaction, string actor,
        string action, int? loanId, string? requestId, int? status, string? detail, string? occurredAt = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_events (occurred_at, actor, action, loan_id, request_id, status, detail)
            VALUES ($at, $actor, $action, $loan, $request, $status, $detail)
            """;
        command.Parameters.AddWithValue("$at", occurredAt ?? Now());
        command.Parameters.AddWithValue("$actor", actor);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$loan", (object?)loanId ?? DBNull.Value);
        command.Parameters.AddWithValue("$request", (object?)requestId ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
