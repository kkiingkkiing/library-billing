// Coordinates library data lookup, late-fee calculation, and invoice issuance.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Library.Billing;

public record ReturnItem(int Id, string Title, [property: JsonPropertyName("patron_id")] string PatronId);

public sealed class InvoiceDesk(IHttpClientFactory clients, InvoiceStore store)
{
    private enum LibraryFailure { NotFound, Unavailable, TimedOut, InvalidResponse, InvalidFormat, Empty }

    private sealed class LibraryReadException(LibraryFailure failure) : Exception
    {
        public LibraryFailure Failure => failure;
    }

    // Calls the library API and classifies every way the read can fail.
    private async Task<T> Fetch<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            using var response = await clients.CreateClient("library").GetAsync(path, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new LibraryReadException(LibraryFailure.NotFound);
            if (!response.IsSuccessStatusCode) throw new LibraryReadException(LibraryFailure.Unavailable);
            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new LibraryReadException(LibraryFailure.Empty);
        }
        catch (HttpRequestException) { throw new LibraryReadException(LibraryFailure.Unavailable); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        { throw new LibraryReadException(LibraryFailure.TimedOut); }
        catch (JsonException) { throw new LibraryReadException(LibraryFailure.InvalidResponse); }
        catch (NotSupportedException) { throw new LibraryReadException(LibraryFailure.InvalidFormat); }
    }

    // Reads library data for invoice work; failures become billing errors.
    private async Task<T> ReadLibrary<T>(string path, CancellationToken ct) where T : class
    {
        try { return await Fetch<T>(path, ct); }
        catch (LibraryReadException e)
        {
            throw e.Failure switch
            {
                LibraryFailure.NotFound => new BillingException(404, "Library record not found."),
                LibraryFailure.TimedOut => new BillingException(504, "Library service timed out."),
                LibraryFailure.Empty => new BillingException(502, "Invalid library response."),
                _ => new BillingException(502, "Cannot read data from the library. Try again.")
            };
        }
    }

    // A loan is usable only when it matches the request, has a valid member ID and a due date.
    private static bool TryReadLoan(Loan? loan, int loanId, out DateOnly due)
    {
        due = default;
        return loan is not null && loan.Id == loanId && PatronId.IsValid(loan.PatronId)
            && DateOnly.TryParseExact(loan.DueDate, "yyyy-MM-dd", out due);
    }

    // Gets the returned-loan list shown on the calculator page.
    public async Task<ReturnItem[]> Returns(CancellationToken ct)
    {
        var rows = await ReadLibrary<ReturnItem[]>("api/billing/returned-loans", ct);
        if (rows.Any(r => r is null || r.Id <= 0 || string.IsNullOrWhiteSpace(r.Title) || !PatronId.IsValid(r.PatronId)))
            throw new BillingException(502, "Invalid returned loan data.");
        return rows;
    }

    // Validates return data and calculates the amount without saving it.
    public async Task<Invoice> Calculate(int loanId, CancellationToken ct)
    {
        if (loanId <= 0) throw new BillingException(400, "Loan ID must be positive.");
        var loan = await ReadLibrary<Loan>($"api/billing/loans/{loanId}", ct);
        if (!TryReadLoan(loan, loanId, out var due)) throw new BillingException(502, "Invalid loan data.");
        if (loan.ReturnedDate is null) throw new BillingException(409, "Return the book before finalizing its fee.");
        if (!DateOnly.TryParseExact(loan.ReturnedDate, "yyyy-MM-dd", out var returned))
            throw new BillingException(502, "Invalid return date.");
        var policy = FeePolicy.Current;
        var fee = LateFeeCalculator.Calculate(due, returned, policy);
        return new(loanId, loan.PatronId!, loan.DueDate!, loan.ReturnedDate,
            fee.DaysOverdue, fee.Amount, fee.Currency, policy.Version,
            policy.DailyRateCents, policy.MaximumFeeCents);
    }

    // Estimates the fee for a loan without saving anything. A returned loan is assessed on its
    // return date; an open loan is assessed on the requested date, or today in Toronto.
    public async Task<IResult> Quote(int loanId, string? asOf, CancellationToken ct)
    {
        var assessed = LateFeeCalculator.TorontoDate(DateTimeOffset.UtcNow);
        if (asOf is not null && !DateOnly.TryParseExact(asOf, "yyyy-MM-dd", out assessed))
            return Results.BadRequest(new { error = "Use a valid YYYY-MM-DD assessment date." });
        Loan loan;
        try { loan = await Fetch<Loan>($"api/billing/loans/{loanId}", ct); }
        catch (LibraryReadException e)
        {
            return e.Failure switch
            {
                LibraryFailure.NotFound => Results.NotFound(),
                LibraryFailure.TimedOut => Results.Problem("Library service timed out.", statusCode: 504),
                LibraryFailure.InvalidResponse => Results.Problem("Invalid loan response.", statusCode: 502),
                LibraryFailure.InvalidFormat => Results.Problem("Invalid loan response format.", statusCode: 502),
                LibraryFailure.Empty => Results.Problem("Invalid loan data.", statusCode: 502),
                _ => Results.Problem("Library service unavailable.", statusCode: 502)
            };
        }
        if (!TryReadLoan(loan, loanId, out var due)) return Results.Problem("Invalid loan data.", statusCode: 502);
        if (loan.ReturnedDate is not null && !DateOnly.TryParseExact(loan.ReturnedDate, "yyyy-MM-dd", out assessed))
            return Results.Problem("Invalid return date.", statusCode: 502);
        var quote = LateFeeCalculator.Calculate(due, assessed);
        return Results.Ok(new { loanId, dueDate = due.ToString("yyyy-MM-dd"),
            assessedDate = assessed.ToString("yyyy-MM-dd"), isEstimate = loan.ReturnedDate is null,
            quote.DaysOverdue, quote.Amount, quote.Currency });
    }

    // Returns an existing invoice or calculates and saves a new one.
    public async Task<Invoice> Issue(int id, string actor, CancellationToken ct) =>
        store.Find(id) ?? await store.CreateOrGetAsync(await Calculate(id, ct), ct, actor);
}
