// 도서관으로 나가는 HTTP 요청의 추적과 오류 처리
using System.Diagnostics;
using System.Net;

namespace Library.Billing;

public sealed class LibraryHttpHandler(IHttpContextAccessor accessor, ILogger<LibraryHttpHandler> logger)
    : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // 같은 요청 ID를 전달하고 호출 시간을 측정
        var id = accessor.HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");
        request.Headers.Remove("X-Request-ID");
        request.Headers.Add("X-Request-ID", id);
        var timer = Stopwatch.StartNew();
        var status = 0;
        try
        {
            var response = await base.SendAsync(request, ct);
            status = (int)response.StatusCode;

            // 요청 제한(429)은 대기 시간과 함께 전달 자동 재시도x
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                var seconds = retry?.Delta?.TotalSeconds ??
                    (retry?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 1);
                var bounded = (int)Math.Clamp(Math.Ceiling(seconds), 1, 300);
                response.Dispose();
                throw new BillingException(429, "Library service rate limited this request. Retry later.", bounded);
            }
            return response;
        }
        // 인증 키, 본문 없이 연결 오류 종류만 기록
        catch (HttpRequestException error)
        {
            logger.LogWarning("upstream_transport_error request_id={RequestId} error_kind={ErrorKind} inner_type={InnerType}",
                id, error.HttpRequestError, error.InnerException?.GetType().Name ?? "none");
            throw;
        }
        // 성공 여부와 관계없이 호출 결과와 소요 시간을 기록
        finally
        {
            logger.LogInformation("upstream request_id={RequestId} status={Status} duration_ms={DurationMs}",
                id, status, timer.Elapsed.TotalMilliseconds);
        }
    }
}
