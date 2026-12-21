using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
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

    private readonly TimeProvider _clock;
    private readonly WebhookAudit _audit;
    private readonly DateTimeOffset _started;
    private DateTimeOffset? _lastReceivedSms;
    private readonly object _heartbeat = new();
    private readonly Queue<string> _pingIds = new();
    private DateTimeOffset _lastPing;

    public SmsGateSmsProvider(HttpClient http, Configuration settings, SmsReceivedHandler inbox, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _audit = new WebhookAudit(_clock);
        _started = _lastPing = _clock.GetUtcNow();
        string Setting(string name) => settings.GetRequiredProviderSetting("SmsGate", name);
        _http = http;
        _http.BaseAddress = new Uri(Setting("Url").TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(5);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(Setting("Username") + ":" + Setting("Password")));
        _http.DefaultRequestHeaders.Authorization = new("Basic", auth);
        _key = Encoding.UTF8.GetBytes(Setting("SigningKey"));
        _inbox = inbox;
    }

    private bool MissingIncomingSms(DateTimeOffset now)
    {
        var local = SendWindow.PracticeTime(now);
        if (local.Hour is < 7 or >= 17) return false;
        // Allow one missed hourly test and five minutes for the next one to arrive.
        var cutoff = local.AddMinutes(-125);
        return cutoff.Hour >= 7 && cutoff >= _started
            && (_lastReceivedSms == null || _lastReceivedSms <= cutoff);
    }

    public async Task<PhoneStatusResponse> PhoneStatusAsync()
    {
        string? fault = null;
        try
        {
            var hooks = await _http.GetFromJsonAsync<JsonElement[]>("webhooks");
            bool Registered(string name) => hooks?.Any(h => h.GetProperty("event").GetString() == name
                && h.GetProperty("url").GetString() == "https://office.massey-smiles.co.nz/smsgateway/webhooks/smsgate") == true;
            if (!Registered("sms:received")) fault = "Incoming SMS webhook missing";
            else if (!Registered("system:ping")) fault = "Gateway ping webhook missing";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            fault = "Check SMS Gateway service, Wi-Fi and credentials";
        }
        lock (_heartbeat)
        {
            var now = _clock.GetUtcNow().ToUniversalTime();
            PhoneStatusResponse Snapshot(bool up, string legacy, string detail) => new(up, legacy)
            {
                ObservedAt = now,
                LastPingAt = _pingIds.Count == 0 ? null : _lastPing.ToUniversalTime(),
                LastIncomingAt = _lastReceivedSms?.ToUniversalTime(),
                OperationalDetail = detail
            };
            if (fault != null) return Snapshot(false, fault, fault);
            if (now - _lastPing >= TimeSpan.FromMinutes(10))
                return Snapshot(false, "No gateway ping for 10 minutes", "Gateway ping overdue");
            if (MissingIncomingSms(now))
                return Snapshot(false, "No incoming SMS for 2 hours 5 minutes. Check the test sender and send a test SMS", "Incoming SMS overdue");
            var ping = _pingIds.Count == 0 ? "Waiting for first gateway ping" : $"Last ping {(int)(now - _lastPing).TotalSeconds}s ago";
            var sms = _lastReceivedSms is { } last ? $"last incoming SMS {SendWindow.PracticeTime(last):ddd HH:mm}" : "waiting for first incoming SMS";
            return Snapshot(true, $"{ping}, {sms}", _pingIds.Count == 0 ? "Waiting for first gateway ping" : "Gateway connected");
        }
    }

    public async Task<string> ProbeAsync()
    {
        var ping = PingAsync(_http.BaseAddress!.Host);
        var started = _clock.GetTimestamp();
        string result;
        try
        {
            using var response = await _http.GetAsync("webhooks");
            result = ((int)response.StatusCode).ToString();
        }
        catch (OperationCanceledException) { result = "timeout"; }
        catch (HttpRequestException ex)
        {
            result = ex.InnerException is SocketException socket
                ? socket.SocketErrorCode.ToString() : ex.HttpRequestError.ToString();
        }
        var elapsed = (long)_clock.GetElapsedTime(started).TotalMilliseconds;
        return $"icmp={await ping} http={result} http_ms={elapsed}";
    }

    public Func<string, Task<string>> PingAsync { get; init; } = PingHostAsync;

    private static async Task<string> PingHostAsync(string host)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 3000);
            return reply.Status == IPStatus.Success ? $"{reply.RoundtripTime}ms" : reply.Status.ToString();
        }
        catch (Exception ex) { return ex.GetType().Name; }
    }

    public async Task<IResult> ReceiveAsync(HttpRequest request)
    {
        var timestamp = request.Headers["X-Timestamp"].ToString();
        var signature = request.Headers["X-Signature"].ToString();
        if (!long.TryParse(timestamp, out var time) || Math.Abs((double)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time) > 300)
            return _audit.Reject(request, "timestamp");
        if (signature.Length != 64 || !signature.All(Uri.IsHexDigit))
            return _audit.Reject(request, "signature_format");

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, request.HttpContext.RequestAborted);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        mac.AppendData(body.GetBuffer(), 0, (int)body.Length);
        mac.AppendData(Encoding.UTF8.GetBytes(timestamp));
        if (!CryptographicOperations.FixedTimeEquals(mac.GetHashAndReset(), Convert.FromHexString(signature)))
            return _audit.Reject(request, "signature_mismatch");

        Envelope? hook;
        try { hook = JsonSerializer.Deserialize<Envelope>(body.GetBuffer().AsSpan(0, (int)body.Length), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { return _audit.Reject(request, "invalid_json", authenticated: true); }
        if (hook?.Payload is not { } sms || string.IsNullOrWhiteSpace(hook.DeviceId) || string.IsNullOrWhiteSpace(hook.Id))
            return _audit.Reject(request, "invalid_envelope", authenticated: true);
        if (hook.Event == "system:ping" && sms.Health.ValueKind == JsonValueKind.Object)
        {
            lock (_heartbeat)
            {
                if (!_pingIds.Contains(hook.Id))
                {
                    _lastPing = _clock.GetUtcNow();
                    _pingIds.Enqueue(hook.Id);
                    // Gateway retries can span two days at five-minute ping intervals.
                    if (_pingIds.Count > 2 * 24 * 12) _pingIds.Dequeue();
                }
            }
            return Results.Ok();
        }
        if (hook.Event != "sms:received" || string.IsNullOrWhiteSpace(sms.Sender) || sms.Message == null || sms.ReceivedAt == default)
            return _audit.Reject(request, "invalid_event_or_payload", authenticated: true);
        lock (_heartbeat)
        {
            if (sms.ReceivedAt <= _clock.GetUtcNow().AddMinutes(1) &&
                (_lastReceivedSms == null || sms.ReceivedAt > _lastReceivedSms))
                _lastReceivedSms = sms.ReceivedAt;
        }
        if (sms.Message.Trim().Equals("SMS-BRIDGE-HEARTBEAT", StringComparison.OrdinalIgnoreCase)) return Results.Ok();

        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(hook.DeviceId + "/" + hook.Id)).AsSpan(0, 16));
        try
        {
            _inbox.ReceiveOnce(id, sms.Sender, sms.Message, sms.ReceivedAt.LocalDateTime);
        }
        catch
        {
            Logger.LogError(SmsProviderType.SmsGate, "SmsGateWebhookFailed",
                $"reason=inbox trace={request.HttpContext.TraceIdentifier}", new SmsBridgeId(id), new ProviderMessageId(id));
            throw;
        }
        return Results.Ok();
    }

    private record Envelope(string DeviceId, string Id, string Event, Payload Payload);
    private record Payload(string? Sender, string? Message, DateTimeOffset ReceivedAt, JsonElement Health);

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

    public async Task<(SmsStatus Status, string? Error)> CheckAsync(SmsBridgeId id, int attempt)
    {
        var key = AttemptId(id, attempt);
        return await ReadStatusAsync(id, key);
    }

    private async Task<(SmsStatus Status, string? Error)> ReadStatusAsync(SmsBridgeId id, Guid key)
    {
        try
        {
            var result = await _http.GetFromJsonAsync<JsonElement>($"message/{key:D}");
            var state = result.GetProperty("state").GetString() switch
            {
                "Sent" => SmsStatus.Sent,
                "Delivered" => SmsStatus.Delivered,
                "Failed" or "Cancelled" => SmsStatus.Failed,
                _ => SmsStatus.Pending
            };
            var now = DateTime.Now;
            _recent[id] = new(id, new(key), state, _recent.GetValueOrDefault(id)?.SentAt ?? now, now);
            foreach (var item in _recent.Where(pair => pair.Value.StatusAt < now.AddDays(-1)))
                _recent.TryRemove(item.Key, out _);
            string? error = null;
            if (state == SmsStatus.Failed && result.TryGetProperty("recipients", out var recipients)
                && recipients.ValueKind == JsonValueKind.Array)
                error = recipients.EnumerateArray()
                    .Where(r => r.ValueKind == JsonValueKind.Object)
                    .Select(r => r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                    .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
            return (state, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (SmsStatus.Unknown, null);
        }
    }

    public async Task<SmsStatus> GetMessageStatus(SmsBridgeId id) => _recent.TryGetValue(id, out var r)
        ? r.Status : (await ReadStatusAsync(id, id.Value)).Status;
    public ProviderMessageId? GetProviderMessageID(SmsBridgeId id) => _recent.GetValueOrDefault(id)?.ProviderMessageID;
    public Task<IEnumerable<MessageStatusRecord>> GetRecentMessageStatuses() => Task.FromResult(_recent.Values.AsEnumerable());
    public Task<IEnumerable<ReceiveSmsRequest>> GetReceivedMessages() => _inbox.GetReceivedMessages();
    public Task<DeleteMessageResponse> DeleteReceivedMessage(SmsBridgeId id) => _inbox.DeleteReceivedMessage(id);
    public string? SendBlockedReason() => null;
    public bool ReportsSendOutcome => true;
    public event Action<SmsBridgeId, SmsStatus>? SendOutcome { add { } remove { } }
}
