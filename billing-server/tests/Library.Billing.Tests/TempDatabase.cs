// Gives each test its own SQLite file and removes it afterwards.
using Microsoft.Data.Sqlite;

namespace Library.Billing.Tests;

public sealed class TempDatabase : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"billing-test-{Guid.NewGuid()}.db");
    private InvoiceStore? store;
    public InvoiceStore Store => store ??= new InvoiceStore(Path);

    public SqliteConnection Connect()
    {
        var connection = new SqliteConnection($"Data Source={Path}");
        connection.Open();
        return connection;
    }

    public object? Scalar(string sql)
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Execute(string sql)
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        store?.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(Path + suffix);
    }
}

public static class Samples
{
    public static readonly DateOnly Due = new(2026, 11, 22);
    public static Invoice Invoice(int loanId = 1, string patron = "123456", decimal amount = 1.50m) =>
        new(loanId, patron, "2026-11-20", "2026-11-23", 3, amount, "USD");
    public static string Key() => Guid.NewGuid().ToString();

    public static BillingException Rejects(int status, Action action)
    {
        var error = Assert.Throws<BillingException>(action);
        Assert.Equal(status, error.StatusCode);
        return error;
    }
}
