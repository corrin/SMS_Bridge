using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    public class PrincipleWebhookService
    {
        private const string SignatureHeader = "X-Principle-Signature";
        private const string TimestampHeader = "X-Principle-Timestamp";

        private readonly Configuration _fileConfiguration;
        private readonly PrincipleApiClient _principleApi;
        private readonly PrincipleOutboundSmsStore _store;
        private readonly SmsQueueService _smsQueue;
        private readonly BridgeHealth _health;

        public PrincipleWebhookService(
            Configuration fileConfiguration,
            PrincipleApiClient principleApi,
            PrincipleOutboundSmsStore store,
            SmsQueueService smsQueue,
            BridgeHealth health)
        {
            _fileConfiguration = fileConfiguration;
            _principleApi = principleApi;
            _store = store;
            _smsQueue = smsQueue;
            _health = health;
        }

        public async Task<IResult> HandleAsync(HttpRequest request)
        {
            using var _ = _health.Track("Principle webhook");

            if (!_principleApi.Enabled)
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: "Principle webhook received but Principle integration is disabled"
                );
                return Results.NotFound();
            }
            else
            {
                // Happy case handled below
            }

            Logger.LogInfo(
                provider: SmsProviderType.SmsGate,
                eventType: "PrincipleWebhook",
                details: $"Principle webhook received from {request.HttpContext.Connection.RemoteIpAddress}"
            );

            var body = await ReadBodyAsync(request);

            Logger.LogInfo(
                provider: SmsProviderType.SmsGate,
                eventType: "PrincipleWebhookPayload",
                details: $"Raw webhook body: {body}"
            );

            var secret = _fileConfiguration.GetSetting("Principle:WEBHOOK_SECRET");
            if (string.IsNullOrWhiteSpace(secret))
            {
                Logger.LogError(
                    provider: SmsProviderType.SmsGate,
                    eventType: "Configuration",
                    details: "Principle webhook secret is not configured but Principle is enabled"
                );
                return Results.Problem(
                    title: "SMS Gateway Configuration Error",
                    detail: "Principle webhook secret is not configured",
                    statusCode: 500
                );
            }
            else
            {
                // Happy case handled below
            }

            if (!request.Headers.TryGetValue(SignatureHeader, out var signature) ||
                !request.Headers.TryGetValue(TimestampHeader, out var timestamp))
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook rejected: missing X-Principle-Signature or X-Principle-Timestamp header from {request.HttpContext.Connection.RemoteIpAddress}"
                );
                return Results.Unauthorized();
            }
            else
            {
                // Happy case handled below
            }

            if (!VerifySignature(secret, timestamp.ToString(), body, signature.ToString()))
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook rejected: invalid signature from {request.HttpContext.Connection.RemoteIpAddress}"
                );
                return Results.BadRequest("Invalid Principle webhook signature");
            }
            else
            {
                // Happy case handled below
            }

            PrincipleWebhookPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize(body, AppJsonSerializerContext.Default.PrincipleWebhookPayload);
            }
            catch (JsonException)
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook rejected: invalid JSON body from {request.HttpContext.Connection.RemoteIpAddress}"
                );
                return Results.BadRequest("Invalid Principle webhook JSON");
            }

            if (payload?.Data == null)
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook rejected: null payload data from {request.HttpContext.Connection.RemoteIpAddress}"
                );
                return Results.BadRequest("Principle webhook payload is empty");
            }
            else
            {
                // Happy case handled below
            }

            // Principle sends many event types (patient.created test events, etc.). Only
            // message.created carries an SMS; everything else must be acknowledged with 200,
            // because a 4xx counts as a delivery failure and 10 failures disable the webhook.
            if (!string.Equals(payload.EventType, "message.created", StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogInfo(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook skipped: eventType is '{payload.EventType}' (only 'message.created' is processed)"
                );
                return Results.Ok(new { status = "skipped", reason = "not a message event" });
            }
            else
            {
                // Happy case handled below
            }

            var data = payload.Data;
            if (string.IsNullOrWhiteSpace(data.Id) ||
                string.IsNullOrWhiteSpace(data.PatientPhoneNumber) ||
                string.IsNullOrWhiteSpace(data.Body) ||
                string.IsNullOrWhiteSpace(data.PracticeId))
            {
                Logger.LogWarning(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook rejected: missing required fields (id={data.Id}, phone={data.PatientPhoneNumber}, body={(data.Body != null ? "present" : "missing")}, practiceId={data.PracticeId})"
                );
                return Results.BadRequest("Principle SMS webhook is missing required message fields");
            }
            else
            {
                // Happy case handled below
            }

            if (string.Equals(data.Direction, "outbound", StringComparison.OrdinalIgnoreCase)
                && string.Equals(data.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                // Principle retries a slow delivery in concurrent bursts; claiming the message
                // id before queueing is what keeps the patient from getting the text twice.
                var smsBridgeId = new SmsBridgeId(Guid.NewGuid());
                var record = new PrincipleOutboundSmsMapRecord(
                    PrincipleMessageId: data.Id,
                    SmsBridgeId: smsBridgeId.Value.ToString(),
                    PatientPhoneNumber: data.PatientPhoneNumber,
                    PatientId: data.PatientId,
                    PracticeId: data.PracticeId,
                    Body: data.Body,
                    ReceivedAt: DateTimeOffset.Now,
                    PracticePhoneNumber: data.PracticePhoneNumber,
                    Delivery: new OutboundDelivery(OutboundSmsStatus.Pending)
                );
                bool claimed;
                try
                {
                    claimed = await _store.AddAsync(record);
                    if (claimed) _smsQueue.QueuePrinciple(record);
                }
                catch
                {
                    Logger.LogError(SmsProviderType.SmsGate, "PrincipleWebhookFailed",
                        $"reason=outbound_handoff trace={request.HttpContext.TraceIdentifier}", smsBridgeId);
                    throw;
                }
                if (!claimed)
                {
                    Logger.LogInfo(
                        provider: SmsProviderType.SmsGate,
                        eventType: "PrincipleWebhook",
                        details: $"Principle webhook duplicate: message id {data.Id} already processed"
                    );
                    return Results.Ok(new { status = "duplicate" });
                }
                Logger.LogInfo(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleOutboundSmsQueued",
                    SMSBridgeID: smsBridgeId,
                    details: $"Queued Principle outbound SMS {data.Id} to {data.PatientPhoneNumber}"
                );

                return Results.Ok(new { status = "queued", smsBridgeId = smsBridgeId.Value.ToString() });
            }
            else
            {
                Logger.LogInfo(
                    provider: SmsProviderType.SmsGate,
                    eventType: "PrincipleWebhook",
                    details: $"Principle webhook skipped: direction is '{data.Direction}' (only 'outbound' is processed)"
                );
                return Results.Ok(new { status = "skipped", reason = "not outbound" });
            }
        }

        private static bool VerifySignature(string secret, string timestamp, string body, string signature)
        {
            var signedBody = Encoding.UTF8.GetBytes($"{timestamp}.{body}");
            var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signedBody))
                .ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected),
                Encoding.UTF8.GetBytes(signature.ToLowerInvariant())
            );
        }

        private static async Task<string> ReadBodyAsync(HttpRequest request)
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }
    }
}
