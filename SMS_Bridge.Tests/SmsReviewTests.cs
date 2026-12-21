using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SMS_Bridge.Models;
using SMS_Bridge.Services;
using SMS_Bridge.SmsProviders;
using Xunit;

namespace SMS_Bridge.Tests;

public partial class SmsGateTests
{
    private readonly FrozenClock _now = new() { Now = DateTimeOffset.Parse("2026-12-21T14:00:00+13:00") };
    private PrincipleOutboundSmsStore Store() => new(_config, Path.Combine(_dir.FullName, "msg_guids"));
    private PrincipleOutboundSmsMapRecord Text(string name, int attempt = 0) =>
        new(name, Guid.NewGuid().ToString(), "+6421000000", "p", "practice", "synthetic body",
            _now.Now.AddMinutes(-40), Delivery: new(OutboundSmsStatus.AwaitingResult,
                GatewayAttempt: attempt, SentAt: _now.Now.AddMinutes(-40)));
    private static ReviewChoice Choice => new(0, "staff", "no_further_contact");

    [Fact]
    public async Task Signed_observation_times_are_utc_and_never_inferred_from_startup_or_age_text()
    {
        var gateway = Provider(_now);
        var queue = new SmsQueueService(gateway, _config, new BridgeHealth(), Store(),
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), _now);
        var first = queue.ReviewStatus(await gateway.PhoneStatusAsync());
        Assert.Null(first.LastPingAt);
        Assert.Null(first.LastIncomingAt);
        var ping = _now.Now;
        await gateway.ReceiveAsync(Hook("signed", ping: true));
        await gateway.ReceiveAsync(Hook("sms", message: "SMS-BRIDGE-HEARTBEAT", receivedAt: ping.AddMinutes(-2)));
        _now.Now = ping.AddSeconds(186);
        await gateway.ReceiveAsync(Hook("signed", ping: true));
        var current = queue.ReviewStatus(await gateway.PhoneStatusAsync());
        Assert.Equal(ping, current.LastPingAt);
        Assert.Equal(TimeSpan.Zero, current.LastPingAt!.Value.Offset);
        Assert.Equal(ping.AddMinutes(-2), current.LastIncomingAt);
        Assert.Equal(_now.Now, current.ObservedAt);
        Assert.Contains("186s ago", current.Detail);
        Assert.Equal("Gateway connected", current.OperationalDetail);
        _now.Now = ping.AddMinutes(11);
        var stale = queue.ReviewStatus(await gateway.PhoneStatusAsync());
        Assert.Equal("Gateway ping overdue", stale.OperationalDetail);
        Assert.Equal(ping, stale.LastPingAt);
        Assert.False(stale.OperationalUp);
    }

    [Fact]
    public async Task Restart_polls_original_attempts_without_resending_before_and_after_review()
    {
        var store = Store();
        var a = Text("one");
        var b = Text("two", 2);
        await store.AddAsync(a);
        await store.AddAsync(b);
        SmsQueueService Restart() => new(Provider(_now), _config, new BridgeHealth(), Store(),
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), _now);
        var q = Restart();
        await q.ProcessAsync();
        Assert.Equal(2, q.ReviewStatus(new(true, "ok")).ReviewCount);
        Assert.False(q.ReviewStatus(new(true, "ok")).Up);
        Assert.True(q.ReviewStatus(new(true, "ok")).OperationalUp);
        Assert.Empty(_phone.Posts);
        var id = Guid.Parse(a.SmsBridgeId);
        var decision = await q.ReviewAsync(id, Choice, default);
        Assert.NotNull(decision);
        Assert.Equal(1, q.ReviewStatus(new(true, "ok")).ReviewCount);
        Assert.False(q.ReviewStatus(new(true, "ok")).Up);
        q = Restart();
        await q.ProcessAsync();
        var outage = q.ReviewStatus(new(false, "offline"));
        Assert.False(outage.OperationalUp);
        Assert.Equal(1, outage.ReviewCount);
        Assert.Empty(_phone.Posts);
        Assert.Equal(2, (await store.UnfinishedAsync()).Count);
        _phone.Posts.Add(id);
        _phone.State = "Failed";
        q = Restart();
        await q.ProcessAsync();
        Assert.Empty(await store.FailedAsync());
        var detail = await store.DetailAsync(id, _now.Now);
        Assert.Equal("failed", detail!.Item.Status);
        Assert.Equal(decision, detail.Item.Review);
        Assert.Null(await store.ReviewAsync(id, Choice, _now));
        _phone.State = "Sent";
        _phone.Posts.Add(new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{b.SmsBridgeId}/2")).AsSpan(0, 16)));
        q = Restart();
        await q.ProcessAsync();
        Assert.Equal(2, _phone.Posts.Count);
        Assert.True(q.ReviewStatus(new(true, "ok")).Up);
        Assert.Null(await store.DetailAsync(Guid.Parse(b.SmsBridgeId), _now.Now));
    }

    [Fact]
    public async Task Stray_file_with_no_review_key_cannot_suppress_retry_or_terminal_alert()
    {
        var store = Store();
        var a = Text("one");
        await store.AddAsync(a);
        var stray = Directory.CreateDirectory(Path.Combine(_dir.FullName, "msg_guids", "reviews"));
        File.WriteAllText(Path.Combine(stray.FullName, $"{a.SmsBridgeId}-0.json"), "{}");
        Assert.Null(Assert.Single(await store.ReviewsAsync(_now.Now)).Review);
        _phone.Posts.Add(Guid.Parse(a.SmsBridgeId));
        _phone.State = "Failed";
        var q = new SmsQueueService(Provider(_now), _config, new BridgeHealth(), store,
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), _now);
        await q.ProcessAsync();
        var retry = Assert.Single(await store.UnfinishedAsync());
        Assert.Equal(OutboundSmsStatus.Pending, retry.Delivery!.Status);
        Assert.Equal(1, retry.Delivery.GatewayAttempt);
        await store.UpdateAsync(retry with { Delivery = new(OutboundSmsStatus.Failed, FinishedAt: _now.Now) });
        Assert.Single(await store.FailedAsync());
    }

    [Fact]
    public async Task Review_is_atomic_idempotent_and_preserves_the_delivery_result()
    {
        var store = Store();
        var a = Text("one");
        var id = Guid.Parse(a.SmsBridgeId);
        await store.AddAsync(a);
        var file = Directory.GetFiles(Path.Combine(_dir.FullName, "msg_guids")).Single();
        var before = File.ReadAllBytes(file);
        Assert.Null(await store.ReviewAsync(id, Choice with { Attempt = 1 }, _now));
        using (File.Open(file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => store.ReviewAsync(id, Choice, _now));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Null(Assert.Single(await store.ReviewsAsync(_now.Now)).Review);
        var results = await Task.WhenAll(store.ReviewAsync(id, Choice, _now), store.ReviewAsync(id, Choice, _now));
        Assert.NotNull(results[0]);
        Assert.Equal(results[0], results[1]);
        Assert.Null(await store.ReviewAsync(id, Choice with { Reviewer = "other" }, _now));
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!));
        var saved = Assert.Single(await Store().UnfinishedAsync());
        Assert.Equal(a.Delivery, saved.Delivery! with { Review = null });
        Assert.True(saved.Delivery!.Reviewed);
        await store.UpdateAsync(a);
        await store.UpdateManyAsync([a]);
        Assert.Equal(results[0], (await Store().DetailAsync(id, _now.Now))!.Item.Review);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateAsync(a with
            { Delivery = a.Delivery! with { GatewayAttempt = 1 } }));
    }

    [Fact]
    public async Task Reviewed_lookup_survives_expiry_and_late_confirmation_without_a_resend()
    {
        var store = Store();
        var a = Text("one") with { ReceivedAt = _now.Now.AddYears(-5) };
        await store.AddAsync(a);
        var id = Guid.Parse(a.SmsBridgeId);
        var queue = new SmsQueueService(Provider(_now), _config, new BridgeHealth(), store,
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), _now);
        await queue.ProcessAsync();
        var decision = await queue.ReviewAsync(id, Choice, default);
        Assert.NotNull(decision);
        await store.AddAsync(Text("two"));
        _now.Now = _now.Now.AddMinutes(2);
        _phone.Posts.Add(id);
        await queue.ProcessAsync();
        var item = (await Store().DetailAsync(id, _now.Now))!.Item;
        Assert.Equal("sent", item.Status);
        Assert.Equal(decision, item.Review);
        Assert.Single(_phone.Posts);
    }

    [Fact]
    public async Task History_is_scoped_and_only_allowlisted_activity_is_returned()
    {
        var store = Store();
        var first = Text("one");
        await store.AddAsync(first);
        var sent = Text("two") with { ReceivedAt = _now.Now.AddMinutes(-11), Body = "later",
            Delivery = new(OutboundSmsStatus.Sent, FinishedAt: _now.Now) };
        await store.AddAsync(sent);
        await store.AddAsync(sent with { PrincipleMessageId = "three", PatientId = "other", SmsBridgeId = Guid.NewGuid().ToString() });
        await store.AddAsync(sent with { PrincipleMessageId = "four", PracticeId = "other", SmsBridgeId = Guid.NewGuid().ToString() });
        var logs = Directory.CreateDirectory(Path.Combine(_dir.FullName, "od_logs"));
        void Log(int minute, string type, string detail = "private")
        {
            var time = first.ReceivedAt.AddMinutes(minute);
            File.AppendAllText(Path.Combine(logs.FullName, $"SMS_Log_{time.LocalDateTime:yyyyMMdd}.log"),
                JsonSerializer.Serialize(new { Timestamp = time, EventType = type, Details = detail }) + Environment.NewLine);
        }
        Log(8, "SendingHeld");
        Log(15, "PhoneProbe", "icmp=x http=timeout http_ms=999");
        Log(16, "PhoneProbe", "icmp=x http=ConnectionRefused http_ms=1");
        Log(17, "PhoneProbe", "icmp=x http=200 http_ms=1");
        Log(17, "SendingResumed");
        Log(35, "PrincipleInboundSmsCreated");
        var id = Guid.Parse(first.SmsBridgeId);
        var d = await store.DetailAsync(id, _now.Now);
        Assert.True(d!.HistoryAvailable);
        Assert.Null(d.Item.Review);
        Assert.Equal("later", Assert.Single(d.Later).Body);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(d));
        Assert.Equal(new[] { "received", "submitted", "sending_held", "phone_timeout", "phone_refused",
            "phone_ok", "sending_resumed", "incoming" }, d.Timeline.Select(e => e.Event));
        await store.UpdateAsync(first with { PatientId = null });
        Assert.False((await store.DetailAsync(id, _now.Now))!.RelatedAvailable);
    }

    [Fact]
    public async Task Review_endpoints_require_private_listener_and_both_keys()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var store = Store();
        var first = Text("one");
        await store.AddAsync(first);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new SmsQueueService(Provider(_now), _config, new BridgeHealth(), store,
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), _now));
        builder.Services.AddSingleton<TimeProvider>(_now);
        builder.Services.AddApiKeyAuthentication("test", SmsProviderType.SmsGate);
        await using var app = builder.Build();
        var port = 5170;
        app.Use(async (ctx, next) =>
        {
            ctx.Connection.LocalIpAddress = IPAddress.Loopback;
            ctx.Connection.LocalPort = port;
            await next();
        });
        var marker = Path.Combine(_dir.FullName, "bridge.switch");
        app.MapSmsReviews("private", marker);
        await app.StartAsync();
        var client = app.GetTestClient();
        const string list = "/smsgateway/reviews/";
        var path = list + first.SmsBridgeId;
        client.DefaultRequestHeaders.Add("X-Review-Key", "private");
        client.DefaultRequestHeaders.Add("X-API-Key", "test");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(list)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, Choice)).StatusCode);
        port = 5171;
        client.DefaultRequestHeaders.Remove("X-API-Key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(list)).StatusCode);
        client.DefaultRequestHeaders.Add("X-API-Key", "test");
        client.DefaultRequestHeaders.Remove("X-Review-Key");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, Choice)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Review-Key", "private");
        var items = await client.GetStringAsync(list);
        Assert.DoesNotContain("synthetic body", items);
        var detail = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("unconfirmed", detail.GetProperty("item").GetProperty("status").GetString());
        Assert.Equal("submitted", detail.GetProperty("timeline")[1].GetProperty("event").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, Choice with { Reason = "sent" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, Choice with { Attempt = 3 })).StatusCode);
        File.WriteAllText(marker, "migration");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(path, Choice)).StatusCode);
        Assert.Null(Assert.Single(await store.ReviewsAsync(_now.Now)).Review);
        File.Delete(marker);
        var response = await client.PostAsJsonAsync(path, Choice);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("staff", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reviewer").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(list + Guid.NewGuid())).StatusCode);
    }
}
