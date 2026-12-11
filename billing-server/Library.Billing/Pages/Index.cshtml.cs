// Handles calculator page lookups and invoice issuance requests.
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Library.Billing.Pages;

public class IndexModel(InvoiceDesk desk, InvoiceStore store) : PageModel
{
    // Returned loans, selection, invoice details, and any error shown on the page.
    public ReturnItem[] Loans { get; private set; } = [];
    public ReturnItem? Selected { get; private set; }
    public Invoice? Fee { get; private set; }
    public bool Issued { get; private set; }
    public string? Error { get; private set; }

    // Handles page display requests.
    public Task<IActionResult> OnGetAsync(int? loan, CancellationToken ct) => Load(loan, false, ct);
    // Verifies the form origin before issuing an invoice.
    public Task<IActionResult> OnPostAsync(int loan, CancellationToken ct)
    {
        var origin = Request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"{Request.Scheme}://{Request.Host}")
            return Task.FromResult<IActionResult>(StatusCode(403));
        return Load(loan, true, ct);
    }

    // Loads the selected loan and redirects to the details page after an issuance request.
    private async Task<IActionResult> Load(int? loan, bool issue, CancellationToken ct)
    {
        try
        {
            Loans = await desk.Returns(ct);
            if (!ModelState.IsValid) return BadRequest();
            if (loan is null) return Page();
            Selected = Loans.FirstOrDefault(row => row.Id == loan);
            if (Selected is null) return BadRequest();
            if (issue)
            {
                await desk.Issue(loan.Value, "local-admin-page", ct);
                return RedirectToPage(new { loan });
            }
            Fee = store.Find(loan.Value);
            Issued = Fee is not null;
            Fee ??= await desk.Calculate(loan.Value, ct);
        }
        // Converts business errors into HTTP status codes and page messages.
        catch (BillingException e)
        {
            if (e.RetryAfterSeconds is { } retry)
                Response.Headers.RetryAfter = retry.ToString();
            Response.StatusCode = e.StatusCode;
            Error = e.Message;
        }
        return Page();
    }
}
