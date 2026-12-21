using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SMS_Bridge.Models;

namespace SMS_Bridge.Services;

public record ReviewChoice(int? Attempt, string Reviewer, string Reason);
public record ReviewDecision(DateTimeOffset At, string Reviewer, string Reason);
public record ReviewItem(Guid BridgeId, int Attempt, string PrincipleMessageId, string? PatientId,
    string PhoneNumber, DateTimeOffset ReceivedAt, string Status, ReviewDecision? Review);
public record LaterText(DateTimeOffset ReceivedAt, string Body, string Status);
public record ReviewEvent(DateTimeOffset At, string Event);
public record ReviewDetail(ReviewItem Item, string Body, LaterText[] Later,
    ReviewEvent[] Timeline, bool HistoryAvailable, bool RelatedAvailable);

public static class SmsReviews
{
    public static void MapSmsReviews(this WebApplication app, string key, string? switchMarker = null)
    {
        switchMarker ??= Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + ".switch";
        var expected = Encoding.UTF8.GetBytes(key);
        var marker = new object();
        app.Use(async (context, next) =>
        {
            var local = context.Connection.LocalPort == 5171;
            var review = context.GetEndpoint()?.Metadata.Contains(marker) == true;
            if (local || review)
            {
                context.Response.Headers.CacheControl = "no-store";
                var supplied = context.Request.Headers["X-Review-Key"];
                if (!local || !IPAddress.Loopback.Equals(context.Connection.LocalIpAddress)
                    || !review
                    || supplied.Count != 1
                    || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(supplied[0] ?? "")))
                {
                    context.Response.StatusCode = 404;
                    return;
                }
            }
            await next();
        });
        var group = app.MapGroup("/smsgateway/reviews").WithMetadata(marker).RequireAuthorization();
        group.MapGet("", async (PrincipleOutboundSmsStore store, TimeProvider clock) =>
            Results.Ok(new { items = await store.ReviewsAsync(clock.GetUtcNow()) }));
        group.MapGet("/{id:guid}", async (Guid id, PrincipleOutboundSmsStore store, TimeProvider clock) =>
            await store.DetailAsync(id, clock.GetUtcNow()) is { } detail ? Results.Ok(detail) : Results.NotFound());
        group.MapPost("/{id:guid}", async (Guid id, ReviewChoice choice, SmsQueueService queue, CancellationToken token) =>
        {
            if (File.Exists(switchMarker)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (choice.Attempt is null or < 0 || string.IsNullOrWhiteSpace(choice.Reviewer)
                || choice.Reviewer.Length > 254 || choice.Reviewer.Any(char.IsControl)
                || choice.Reason is not ("contacted_separately" or "no_further_contact"))
                return Results.BadRequest();
            return await queue.ReviewAsync(id, choice, token) is { } decision ? Results.Ok(decision) : Results.Conflict();
        });
    }
}

public partial class PrincipleOutboundSmsStore
{
    private static string State(PrincipleOutboundSmsMapRecord r) => r.Delivery?.Status switch
    {
        OutboundSmsStatus.Pending => "pending",
        OutboundSmsStatus.AwaitingResult => "unconfirmed",
        OutboundSmsStatus.Sent => "sent",
        OutboundSmsStatus.Failed => "failed",
        _ => "unknown"
    };

    private static ReviewItem? Item(PrincipleOutboundSmsMapRecord r, DateTimeOffset now)
    {
        if (r.Delivery is not { } d || !Guid.TryParse(r.SmsBridgeId, out var id)) return null;
        var open = d.Status == OutboundSmsStatus.AwaitingResult && now - d.SentAt >= SmsQueueService.ReviewAfter;
        if (!open && d.Status is not (OutboundSmsStatus.Failed or OutboundSmsStatus.Sent)) return null;
        var decision = d.Reviewed && d.Review is { } review
            ? new ReviewDecision(review.At, review.Reviewer, review.Reason) : null;
        if (!open && decision == null) return null;
        return new(id, d.GatewayAttempt, r.PrincipleMessageId, r.PatientId, r.PatientPhoneNumber, r.ReceivedAt, State(r), decision);
    }

    public async Task<ReviewItem[]> ReviewsAsync(DateTimeOffset now) =>
        (await LoadAsync()).Select(r => Item(r, now)).OfType<ReviewItem>().OrderBy(i => i.ReceivedAt).ToArray();

    public async Task<ReviewDecision?> ReviewAsync(Guid id, ReviewChoice choice, TimeProvider clock)
    {
        await SaveLock.WaitAsync();
        try
        {
            var records = await LoadUnsafeAsync();
            var r = records.SingleOrDefault(x => x.SmsBridgeId == id.ToString());
            var now = clock.GetUtcNow().ToUniversalTime();
            if (r == null || Item(r, now) is not { Status: "unconfirmed" } item || item.Attempt != choice.Attempt)
                return null;
            if (item.Review is { } existing)
                return existing.Reviewer == choice.Reviewer && existing.Reason == choice.Reason ? existing : null;

            var review = new SmsReview(item.Attempt, now, choice.Reviewer, choice.Reason);
            records[records.IndexOf(r)] = r with { Delivery = r.Delivery! with { Review = review } };
            await SaveUnsafeAsync(records);
            Logger.LogInfo(SmsProviders.SmsProviderType.SmsGate, "SmsReviewed",
                $"attempt={review.Attempt} reason={review.Reason}", new SmsBridgeId(id));
            return new(now, choice.Reviewer, choice.Reason);
        }
        finally { SaveLock.Release(); }
    }

    public async Task<ReviewDetail?> DetailAsync(Guid id, DateTimeOffset now)
    {
        var records = await LoadAsync();
        var r = records.SingleOrDefault(x => x.SmsBridgeId == id.ToString());
        if (r == null || Item(r, now) is not { } item) return null;
        var number = NormalisePhoneNumber(r.PatientPhoneNumber);
        var related = !string.IsNullOrWhiteSpace(r.PatientId) && !string.IsNullOrWhiteSpace(r.PracticeId) && number.Length > 0;
        LaterText[] later = !related ? [] : records.Where(x => x.ReceivedAt > r.ReceivedAt && x.PracticeId == r.PracticeId
            && x.PatientId == r.PatientId && NormalisePhoneNumber(x.PatientPhoneNumber) == number)
            .OrderBy(x => x.ReceivedAt).Select(x => new LaterText(x.ReceivedAt, x.Body, State(x))).ToArray();
        var events = new List<ReviewEvent> { new(r.ReceivedAt, "received") };
        var d = r.Delivery!;
        if (d.SentAt is { } submitted) events.Add(new(submitted, "submitted"));
        if (d.FinishedAt is { } finished) events.Add(new(finished, State(r)));
        var history = ReadActivity(d.SentAt ?? r.ReceivedAt, now, events);
        return new(item, r.Body, later, events.OrderBy(e => e.At).ToArray(), history, related);
    }

    private bool ReadActivity(DateTimeOffset start, DateTimeOffset now, List<ReviewEvent> events)
    {
        var end = start.AddHours(1) < now ? start.AddHours(1) : now;
        var complete = true;
        string? lastProbe = null;
        for (var date = start.LocalDateTime.Date; date <= end.LocalDateTime.Date; date = date.AddDays(1))
        {
            var path = Path.Combine(DirectoryPath, "..", "od_logs", $"SMS_Log_{date:yyyyMMdd}.log");
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length > 16 * 1024 * 1024) return false;
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (events.Count >= 128) return false;
                    try
                    {
                        var entry = JsonSerializer.Deserialize(line, AppJsonSerializerContext.Default.LogEntry);
                        if (!DateTimeOffset.TryParse(entry?.Timestamp, out var at)) { complete = false; continue; }
                        if (at < start || at > end) continue;
                        var name = entry!.EventType switch
                        {
                            "SendingHeld" => "sending_held",
                            "SendingResumed" => "sending_resumed",
                            "PrincipleInboundSmsCreated" => "incoming",
                            "PhoneProbe" when entry.Details?.Contains(" http=timeout ") == true => "phone_timeout",
                            "PhoneProbe" when entry.Details?.Contains(" http=ConnectionRefused ") == true => "phone_refused",
                            "PhoneProbe" when entry.Details?.Contains(" http=200 ") == true => "phone_ok",
                            _ => null
                        };
                        if (entry.EventType == "PhoneProbe")
                        {
                            if (name == lastProbe) continue;
                            lastProbe = name;
                        }
                        if (name != null) events.Add(new(at, name));
                    }
                    catch (JsonException) { complete = false; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { complete = false; }
        }
        return complete && lastProbe != null;
    }
}
