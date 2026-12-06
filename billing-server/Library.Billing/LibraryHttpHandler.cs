// Traces outgoing HTTP requests to the library and handles errors.
using System.Diagnostics;
using System.Net;

namespace Library.Billing;

public sealed class LibraryHttpHandler(IHttpContextAccessor accessor, ILogger<LibraryHttpHandler> logger)
    : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // Forwards the request ID and measures call duration.
        var id = accessor.HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");
        request.Headers.Remove("X-Request-ID");
        request.Headers.Add("X-Request-ID", id);
        var timer = Stopwatch.StartNew();
        var status = 0;
        try
        {
            var response = await base.SendAsync(request, ct);
            status = (int)response.StatusCode;

            // Forwards rate limits (429) and their retry delay without automatic retries.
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
        // Logs the connection error type without the service key or request body.
        catch (HttpRequestException error)
        {
            logger.LogWarning("upstream_transport_error request_id={RequestId} error_kind={ErrorKind} inner_type={InnerType}",
                id, error.HttpRequestError, error.InnerException?.GetType().Name ?? "none");
            throw;
        }
        // Logs the result and duration regardless of success.
        finally
        {
            logger.LogInformation("upstream request_id={RequestId} status={Status} duration_ms={DurationMs}",
                id, status, timer.Elapsed.TotalMilliseconds);
        }
    }
}
