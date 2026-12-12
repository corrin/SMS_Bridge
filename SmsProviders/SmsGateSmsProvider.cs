using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SMS_Bridge.Models;
using SMS_Bridge.Services;

namespace SMS_Bridge.SmsProviders;

public sealed class SmsGateSmsProvider : ISmsProvider
{
    private readonly HttpClient _http;
    private readonly SmsReceivedHandler _inbox;
    private readonly byte[] _key;
    private readonly ConcurrentDictionary<SmsBridgeId, MessageStatusRecord> _recent = new();

    public SmsGateSmsProvider(HttpClient http, Configuration settings, SmsReceivedHandler inbox)
    {
        string Setting(string name) => settings.GetRequiredProviderSetting("SmsGate", name);
        _http = http;
        _http.BaseAddress = new Uri(Setting("Url").TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(5);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(Setting("Username") + ":" + Setting("Password")));
        _http.DefaultRequestHeaders.Authorization = new("Basic", auth);
        _key = Encoding.UTF8.GetBytes(Setting("SigningKey"));
        _inbox = inbox;
    }

    public async Task<PhoneStatusResponse> PhoneStatusAsync()
    {
        try
        {
            var hooks = await _http.GetFromJsonAsync<JsonElement[]>("webhooks");
            bool ready = hooks?.Any(h => h.GetProperty("event").GetString() == "sms:received"
                && h.GetProperty("url").GetString()!.EndsWith("/smsgateway/webhooks/smsgate", StringComparison.Ordinal)) == true;
            return new(ready, ready ? "SMS Gateway reachable" : "Incoming SMS webhook missing");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            return new(false, "Check SMS Gateway service, Wi-Fi and credentials");
        }
    }

    public async Task<IResult> ReceiveAsync(HttpRequest request)
    {
        var timestamp = request.Headers["X-Timestamp"].ToString();
        var signature = request.Headers["X-Signature"].ToString();
        if (!long.TryParse(timestamp, out var time) || Math.Abs((double)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time) > 300
            || signature.Length != 64 || !signature.All(Uri.IsHexDigit))
            return Results.Unauthorized();

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, request.HttpContext.RequestAborted);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        mac.AppendData(body.GetBuffer(), 0, (int)body.Length);
        mac.AppendData(Encoding.UTF8.GetBytes(timestamp));
        if (!CryptographicOperations.FixedTimeEquals(mac.GetHashAndReset(), Convert.FromHexString(signature)))
            return Results.Unauthorized();

        Envelope? hook;
        try { hook = JsonSerializer.Deserialize<Envelope>(body.GetBuffer().AsSpan(0, (int)body.Length), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { return Results.BadRequest(); }
        if (hook?.Event != "sms:received" || hook.Payload is not { } sms ||
            string.IsNullOrWhiteSpace(hook.DeviceId) || string.IsNullOrWhiteSpace(hook.Id) ||
            string.IsNullOrWhiteSpace(sms.Sender) || sms.Message == null || sms.ReceivedAt == default)
            return Results.BadRequest();

        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(hook.DeviceId + "/" + hook.Id)).AsSpan(0, 16));
        _inbox.ReceiveOnce(id, sms.Sender, sms.Message, sms.ReceivedAt.LocalDateTime);
        return Results.Ok();
    }

    private record Envelope(string DeviceId, string Id, string Event, Payload Payload);
    private record Payload(string Sender, string Message, DateTimeOffset ReceivedAt);

    private static Guid AttemptId(SmsBridgeId id, int attempt) => attempt == 0 ? id.Value :
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{id.Value:D}/{attempt}")).AsSpan(0, 16));

    public Task<(IResult, SmsBridgeId)> SendSms(SendSmsRequest request, SmsBridgeId id) => SubmitAsync(request, id, 0);

    public async Task<(IResult, SmsBridgeId)> SubmitAsync(SendSmsRequest request, SmsBridgeId id, int attempt)
    {
        if (string.IsNullOrWhiteSpace(request.PhoneNumber) || request.PhoneNumber.IndexOfAny([',',';']) >= 0)
            return (Results.BadRequest(), id);

        var key = AttemptId(id, attempt);
        using var prior = await _http.GetAsync($"message/{key:D}");
        if (prior.StatusCode == HttpStatusCode.NotFound)
        {
            try
            {
                using var response = await _http.PostAsJsonAsync("message", new
                {
                    id = key, phoneNumbers = new[] { request.PhoneNumber },
                    textMessage = new { text = request.Message }, ttl = 600, withDeliveryReport = false
                });
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                    return (Results.BadRequest(), id);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return (Results.StatusCode(503), id);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // The phone may have committed the request. Resolve its ID before any further send.
            }
        }
        else prior.EnsureSuccessStatusCode();

        _recent[id] = new(id, new(key), SmsStatus.Pending, DateTime.Now, DateTime.Now);
        return (Results.Ok(), id);
    }

    public async Task<SmsStatus> CheckAsync(SmsBridgeId id, int attempt)
    {
        var key = AttemptId(id, attempt);
        return await ReadStatusAsync(id, key);
    }

    private async Task<SmsStatus> ReadStatusAsync(SmsBridgeId id, Guid key)
    {
        try
        {
            var result = await _http.GetFromJsonAsync<JsonElement>($"message/{key:D}");
            var state = result.GetProperty("state").GetString() switch
            {
                "Sent" or "Delivered" => SmsStatus.Delivered,
                "Failed" or "Cancelled" => SmsStatus.Failed,
                _ => SmsStatus.Pending
            };
            var now = DateTime.Now;
            _recent[id] = new(id, new(key), state, _recent.GetValueOrDefault(id)?.SentAt ?? now, now);
            foreach (var item in _recent.Where(pair => pair.Value.StatusAt < now.AddDays(-1)))
                _recent.TryRemove(item.Key, out _);
            return state;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            return SmsStatus.Unknown;
        }
    }

    public Task<SmsStatus> GetMessageStatus(SmsBridgeId id) => _recent.TryGetValue(id, out var r)
        ? Task.FromResult(r.Status) : ReadStatusAsync(id, id.Value);
    public ProviderMessageId? GetProviderMessageID(SmsBridgeId id) => _recent.GetValueOrDefault(id)?.ProviderMessageID;
    public Task<IEnumerable<MessageStatusRecord>> GetRecentMessageStatuses() => Task.FromResult(_recent.Values.AsEnumerable());
    public Task<IEnumerable<ReceiveSmsRequest>> GetReceivedMessages() => _inbox.GetReceivedMessages();
    public Task<DeleteMessageResponse> DeleteReceivedMessage(SmsBridgeId id) => _inbox.DeleteReceivedMessage(id);
    public string? SendBlockedReason() => null;
    public bool ReportsSendOutcome => true;
    public event Action<SmsBridgeId, SmsStatus>? SendOutcome { add { } remove { } }
}
