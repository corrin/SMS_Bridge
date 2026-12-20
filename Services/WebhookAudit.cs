using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services;

internal sealed class WebhookAudit(TimeProvider clock)
{
    // Keys are fixed reason codes. Repeated public authentication failures share one window per reason.
    private readonly Dictionary<string, (DateTimeOffset First, int Suppressed)> _windows = new();

    public IResult Reject(HttpRequest request, string reason, bool authenticated = false)
    {
        if (authenticated)
        {
            Logger.LogWarning(SmsProviderType.SmsGate, "SmsGateWebhookRejected",
                $"reason={reason} trace={request.HttpContext.TraceIdentifier}");
            return Results.BadRequest();
        }

        int suppressed;
        lock (_windows)
        {
            var now = clock.GetUtcNow();
            var window = _windows.GetValueOrDefault(reason);
            if (now - window.First < TimeSpan.FromMinutes(1))
            {
                _windows[reason] = (window.First, window.Suppressed + 1);
                return Results.Unauthorized();
            }
            suppressed = window.Suppressed;
            _windows[reason] = (now, 0);
        }
        Logger.LogWarning(SmsProviderType.SmsGate, "SmsGateWebhookRejected",
            $"reason={reason} trace={request.HttpContext.TraceIdentifier} suppressed={suppressed}");
        return Results.Unauthorized();
    }
}
