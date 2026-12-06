// Coordinates library data lookup, late-fee calculation, and invoice issuance.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Library.Billing;

public record ReturnItem(int Id, string Title, [property: JsonPropertyName("patron_id")] string PatronId);

public sealed class InvoiceDesk(IHttpClientFactory clients, InvoiceStore store)
{
    // Calls the library API and handles response errors.
    private async Task<T> ReadLibrary<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            using var response = await clients.CreateClient("library").GetAsync(path, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new BillingException(404, "Library record not found.");
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new BillingException(502, "Invalid library response.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        { throw new BillingException(504, "Library service timed out."); }
        catch (Exception e) when (e is HttpRequestException or JsonException or NotSupportedException)
        { throw new BillingException(502, "Cannot read data from the library. Try again."); }
    }

    // Gets the returned-loan list shown on the calculator page.
    public async Task<ReturnItem[]> Returns(CancellationToken ct)
    {
        var rows = await ReadLibrary<ReturnItem[]>("api/billing/returned-loans", ct);
        if (rows.Any(r => r is null || r.Id <= 0 || string.IsNullOrWhiteSpace(r.Title) || !ValidPatron(r.PatronId)))
            throw new BillingException(502, "Invalid returned loan data.");
        return rows;
    }

    private static bool ValidPatron(string? id) => id is { Length: 6 } && id.All(char.IsAsciiDigit);

    // Validates return data and calculates the amount without saving it.
    public async Task<Invoice> Calculate(int loanId, CancellationToken ct)
    {
        if (loanId <= 0) throw new BillingException(400, "Loan ID must be positive.");
        var loan = await ReadLibrary<Loan>($"api/billing/loans/{loanId}", ct);
        if (loan.Id != loanId || !ValidPatron(loan.PatronId) || !DateOnly.TryParseExact(loan.DueDate, "yyyy-MM-dd", out var due))
            throw new BillingException(502, "Invalid loan data.");
        if (loan.ReturnedDate is null) throw new BillingException(409, "Return the book before finalizing its fee.");
        if (!DateOnly.TryParseExact(loan.ReturnedDate, "yyyy-MM-dd", out var returned))
            throw new BillingException(502, "Invalid return date.");
        var policy = FeePolicy.Current;
        var fee = LateFeeCalculator.Calculate(due, returned, policy);
        return new(loanId, loan.PatronId!, loan.DueDate!, loan.ReturnedDate,
            fee.DaysOverdue, fee.Amount, fee.Currency, policy.Version,
            policy.DailyRateCents, policy.MaximumFeeCents);
    }

    // Returns an existing invoice or calculates and saves a new one.
    public async Task<Invoice> Issue(int id, string actor, CancellationToken ct) =>
        store.Find(id) ?? await store.CreateOrGetAsync(await Calculate(id, ct), ct, actor);
}
