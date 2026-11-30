// 계산기 웹 화면의 조회와 청구서 발행 요청을 처리합니다.
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Library.Billing.Pages;

public class IndexModel(InvoiceDesk desk, InvoiceStore store) : PageModel
{
    // 화면에 보여줄 반납 목록, 선택 항목, 청구 정보와 오류 메시지입니다.
    public ReturnItem[] Loans { get; private set; } = [];
    public ReturnItem? Selected { get; private set; }
    public Invoice? Fee { get; private set; }
    public bool Issued { get; private set; }
    public string? Error { get; private set; }

    // 화면 조회 요청입니다.
    public Task<IActionResult> OnGetAsync(int? loan, CancellationToken ct) => Load(loan, false, ct);
    // 폼 제출 출처를 확인한 뒤 청구서를 발행합니다.
    public Task<IActionResult> OnPostAsync(int loan, CancellationToken ct)
    {
        var origin = Request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"{Request.Scheme}://{Request.Host}")
            return Task.FromResult<IActionResult>(StatusCode(403));
        return Load(loan, true, ct);
    }

    // 선택한 대출의 정보를 준비하고, 발행 요청이면 저장 후 조회 화면으로 이동합니다.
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
                await desk.Issue(loan.Value, ct);
                return RedirectToPage(new { loan });
            }
            Fee = store.Find(loan.Value);
            Issued = Fee is not null;
            Fee ??= await desk.Calculate(loan.Value, ct);
        }
        // 업무 오류를 HTTP 상태 코드와 화면 메시지로 전달합니다.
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
