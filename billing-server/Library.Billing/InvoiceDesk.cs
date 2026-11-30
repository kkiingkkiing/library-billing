// 도서관 정보 조회부터 연체료 계산, 청구서 발행까지 진행합니다.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Library.Billing;

public record ReturnItem(int Id, string Title, [property: JsonPropertyName("patron_id")] string PatronId);

public sealed class InvoiceDesk(IHttpClientFactory clients, InvoiceStore store)
{
    // 도서관 API를 호출하고 응답 오류를 처리합니다.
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

    // 계산기 화면에 표시할 반납 목록을 가져옵니다.
    public async Task<ReturnItem[]> Returns(CancellationToken ct)
    {
        var rows = await ReadLibrary<ReturnItem[]>("api/billing/returned-loans", ct);
        if (rows.Any(r => r is null || r.Id <= 0 || string.IsNullOrWhiteSpace(r.Title) || !ValidPatron(r.PatronId)))
            throw new BillingException(502, "Invalid returned loan data.");
        return rows;
    }

    private static bool ValidPatron(string? id) => id is { Length: 6 } && id.All(char.IsAsciiDigit);

    // 반납 정보를 검증하고 청구 금액을 계산합니다. 아직 저장하지는 않습니다.
    public async Task<Invoice> Calculate(int loanId, CancellationToken ct)
    {
        if (loanId <= 0) throw new BillingException(400, "Loan ID must be positive.");
        var loan = await ReadLibrary<Loan>($"api/billing/loans/{loanId}", ct);
        if (loan.Id != loanId || !ValidPatron(loan.PatronId) || !DateOnly.TryParseExact(loan.DueDate, "yyyy-MM-dd", out var due))
            throw new BillingException(502, "Invalid loan data.");
        if (loan.ReturnedDate is null) throw new BillingException(409, "Return the book before finalizing its fee.");
        if (!DateOnly.TryParseExact(loan.ReturnedDate, "yyyy-MM-dd", out var returned))
            throw new BillingException(502, "Invalid return date.");
        var fee = LateFeeCalculator.Calculate(due, returned);
        return new(loanId, loan.PatronId!, loan.DueDate!, loan.ReturnedDate, fee.DaysOverdue, fee.Amount, fee.Currency);
    }

    // 기존 청구서가 있으면 반환하고, 없으면 계산해서 저장합니다.
    public async Task<Invoice> Issue(int id, CancellationToken ct) =>
        store.Find(id) ?? await store.CreateOrGetAsync(await Calculate(id, ct), ct);
}
