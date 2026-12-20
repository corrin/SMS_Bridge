using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SMS_Bridge.Models;
using SMS_Bridge.Services;
using SMS_Bridge.SmsProviders;
using Xunit;

namespace SMS_Bridge.Tests;

public partial class SmsGateTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly Phone _phone = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["BRIDGE_API_KEY"] = "test",
        ["Providers:SmsGate:Username"] = "user",
        ["Providers:SmsGate:Password"] = "password",
        ["Providers:SmsGate:Url"] = "https://phone.test",
        ["Providers:SmsGate:SigningKey"] = "test-key",
        ["QueueSettings:GiveUpAfterSendingHours"] = "4",
        ["Principle:Enabled"] = "false",
    }).Build();

    public void Dispose() => _dir.Delete(true);

    private SmsGateSmsProvider Provider(TimeProvider? clock = null) => new(new HttpClient(_phone), new(_config),
        new SmsReceivedHandler(SmsProviderType.SmsGate, new BridgeHealth(), directory: _dir.FullName), clock);

    private static HttpRequest Hook(string id, string sender = "+6421000000", string message = "YES", bool ping = false,
        DateTimeOffset? receivedAt = null)
    {
        var request = new DefaultHttpContext().Request;
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        object payload = ping ? new { health = new { status = "pass" } }
            : new { sender, message, receivedAt = receivedAt ?? DateTimeOffset.UtcNow };
        var body = JsonSerializer.Serialize(new { id, deviceId = "phone", @event = ping ? "system:ping" : "sms:received", payload });
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        request.Headers["X-Timestamp"] = time;
        request.Headers["X-Signature"] = Convert.ToHexString(HMACSHA256.HashData("test-key"u8, Encoding.UTF8.GetBytes(body + time)));
        return request;
    }

    [Theory]
    [InlineData("X-Signature")]
    [InlineData("X-Timestamp")]
    [InlineData("changed-body")]
    public async Task Rejected_webhook_leaves_inbox_and_receipt_id_available_for_signed_retry(string fault)
    {
        var gateway = Provider();
        var request = Hook("retry");
        if (fault == "changed-body")
            request.Body = Hook("retry", message: "NO").Body;
        else
            request.Headers.Remove(fault);

        Assert.Equal(401, ((IStatusCodeHttpResult)await gateway.ReceiveAsync(request)).StatusCode);
        Assert.Empty(await gateway.GetReceivedMessages());
        Assert.Empty(_dir.EnumerateFileSystemInfos());

        Assert.Equal(200, ((IStatusCodeHttpResult)await gateway.ReceiveAsync(Hook("retry"))).StatusCode);
        Assert.Equal("YES", Assert.Single(await Provider().GetReceivedMessages()).MessageText);
        Assert.Empty(_phone.Posts);
    }

    [Fact]
    public async Task Only_fresh_signed_pings_restore_health_after_ten_minutes()
    {
        var clock = new FrozenClock();
        clock.Now = clock.Now.AddHours(-1);
        var gateway = Provider(clock);
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        await gateway.ReceiveAsync(Hook("ping", ping: true));
        clock.Now = clock.Now.AddMinutes(10);
        await gateway.ReceiveAsync(Hook("ping", ping: true));
        var bad = Hook("bad", ping: true);
        bad.Headers["X-Signature"] = new string('0', 64);
        await gateway.ReceiveAsync(bad);
        Assert.False((await gateway.PhoneStatusAsync()).Up);
        await gateway.ReceiveAsync(Hook("fresh", ping: true));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        Assert.Empty(await gateway.GetReceivedMessages());
        _phone.HasPing = false;
        Assert.False((await gateway.PhoneStatusAsync()).Up);
    }

    [Fact]
    public async Task One_missed_test_is_tolerated_and_any_new_sms_restores_health()
    {
        const string marker = "SMS-BRIDGE-HEARTBEAT";
        var clock = new FrozenClock();
        var gateway = Provider(clock);
        var first = clock.Now.AddMinutes(56);
        clock.Now = first;
        await gateway.ReceiveAsync(Hook("early", message: marker, receivedAt: first));
        clock.Now = first.AddMinutes(5);
        await gateway.ReceiveAsync(Hook("ping", ping: true));
        Assert.True((await gateway.PhoneStatusAsync()).Up);

        clock.Now = first.AddMinutes(125).AddSeconds(-1);
        await gateway.ReceiveAsync(Hook("ping2", ping: true));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        clock.Now = first.AddHours(2).AddMinutes(5);
        await gateway.ReceiveAsync(Hook("ping3", ping: true));
        await gateway.ReceiveAsync(Hook("early", message: marker, receivedAt: first));
        var forged = Hook("forged", receivedAt: clock.Now);
        forged.Headers["X-Signature"] = new string('0', 64);
        await gateway.ReceiveAsync(forged);
        Assert.False((await gateway.PhoneStatusAsync()).Up);
        await gateway.ReceiveAsync(Hook("patient", message: marker + " please call", receivedAt: clock.Now));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        clock.Now = clock.Now.AddMinutes(125);
        await gateway.ReceiveAsync(Hook("ping4", ping: true));
        Assert.False((await gateway.PhoneStatusAsync()).Up);
        await gateway.ReceiveAsync(Hook("late", "0219999999", " sms-bridge-heartbeat ", receivedAt: clock.Now));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        Assert.Empty(_phone.Posts);
        Assert.Equal(marker + " please call", Assert.Single(await gateway.GetReceivedMessages()).MessageText);
    }

    [Fact]
    public async Task No_sms_warns_at_0905_and_stops_at_1700_practice_time()
    {
        var clock = new FrozenClock();
        var gateway = Provider(clock);
        clock.Now = clock.Now.AddMinutes(125);
        await gateway.ReceiveAsync(Hook("morning", ping: true));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.False((await gateway.PhoneStatusAsync()).Up);
        clock.Now = clock.Now.AddHours(7).AddMinutes(54);
        await gateway.ReceiveAsync(Hook("afternoon", ping: true));
        Assert.False((await gateway.PhoneStatusAsync()).Up);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(17, SendWindow.PracticeTime(clock.Now).Hour);
        Assert.True(SendWindow.IsOpen(clock.Now));
        Assert.True((await gateway.PhoneStatusAsync()).Up);
        Assert.Empty(_phone.Posts);
    }

    [Fact]
    public async Task Signed_retries_survive_restart_and_deletion_without_merging_distinct_replies()
    {
        var gateway = Provider();
        var bad = Hook("bad");
        bad.Headers["X-Signature"] = new string('0', 64);
        Assert.Equal(401, ((IStatusCodeHttpResult)await gateway.ReceiveAsync(bad)).StatusCode);
        await gateway.ReceiveAsync(Hook("one"));
        var restarted = Provider();
        await restarted.ReceiveAsync(Hook("one"));
        var sms = Assert.Single(await restarted.GetReceivedMessages());
        Assert.Equal("YES", sms.MessageText);
        await restarted.DeleteReceivedMessage(sms.MessageID);
        await restarted.ReceiveAsync(Hook("one"));
        Assert.Empty(await restarted.GetReceivedMessages());
        await restarted.ReceiveAsync(Hook("two"));
        await restarted.ReceiveAsync(Hook("three"));
        Assert.Equal(2, (await restarted.GetReceivedMessages()).Count());
    }

    [Fact]
    public async Task Lost_post_response_and_bridge_restart_reconcile_the_same_attempt()
    {
        var id = Guid.NewGuid();
        var store = new PrincipleOutboundSmsStore(_config, _dir.FullName);
        var record = new PrincipleOutboundSmsMapRecord(PrincipleMessageId: "test", SmsBridgeId: id.ToString(),
            PatientPhoneNumber: "+6421000000", PatientId: "p", PracticeId: "practice", Body: "test",
            ReceivedAt: DateTime.Now, Delivery: new(OutboundSmsStatus.Pending));
        await store.AddAsync(record);
        SmsQueueService Queue() => new(Provider(), _config, new BridgeHealth(), store,
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), new FrozenClock { Now = DateTimeOffset.UtcNow });
        await Queue().ProcessAsync();
        Assert.Equal(OutboundSmsStatus.AwaitingResult, (await store.UnfinishedAsync()).Single().Delivery!.Status);
        Assert.Equal(id, Assert.Single(_phone.Posts));
        await Queue().ProcessAsync();
        Assert.Equal(OutboundSmsStatus.Sent, (await store.UnfinishedAsync()).Single().Delivery!.Status);
        Assert.Single(_phone.Posts);
    }

    [Theory]
    [InlineData("Sent", SmsStatus.Sent)]
    [InlineData("Delivered", SmsStatus.Delivered)]
    public async Task Link_loss_before_and_after_submission_never_duplicates_a_text(string state, SmsStatus expected)
    {
        var clock = new FrozenClock { Now = DateTimeOffset.Parse("2026-12-14T10:00:00+13:00") };
        var store = new PrincipleOutboundSmsStore(_config, _dir.FullName);
        var id = Guid.NewGuid();
        var record = new PrincipleOutboundSmsMapRecord(PrincipleMessageId: "first", SmsBridgeId: id.ToString(),
            PatientPhoneNumber: "+6421000000", PatientId: "p", PracticeId: "practice", Body: "test",
            ReceivedAt: clock.Now, Delivery: new(OutboundSmsStatus.Pending));
        await store.AddAsync(record);
        SmsQueueService Queue(SmsGateSmsProvider provider) => new(provider, _config, new BridgeHealth(), store,
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), clock);
        var queue = Queue(Provider(clock));
        _phone.Fail = new TaskCanceledException();
        for (int i = 0; i < 3; i++)
        {
            await queue.ProcessAsync();
            clock.Now = clock.Now.AddMinutes(1);
            Assert.Equal(clock.Now, (await store.UnfinishedAsync()).Single().Delivery!.NextAttemptAt);
        }
        _phone.Fail = null;
        await queue.ProcessAsync();
        Assert.Equal(id, Assert.Single(_phone.Posts));
        clock.Now = clock.Now.AddMinutes(20);
        _phone.Fail = new HttpRequestException();
        await queue.ProcessAsync();
        Assert.Empty(await store.FailedAsync());
        Assert.False(queue.WithSends(new(true, "ok")).Up);
        _phone.Fail = null;
        _phone.Posts.Clear(); // A missing gateway record returns 404.
        var second = Guid.NewGuid();
        await store.AddAsync(record with { PrincipleMessageId = "second", SmsBridgeId = second.ToString() });
        var provider = Provider(clock);
        queue = Queue(provider);
        await queue.ProcessAsync();
        Assert.Equal(second, Assert.Single(_phone.Posts));
        _phone.Posts.Add(id);
        _phone.State = state;
        clock.Now = clock.Now.AddMinutes(1);
        await queue.ProcessAsync();
        Assert.Equal(2, _phone.Posts.Count);
        Assert.Equal(2, (await store.UnfinishedAsync()).Count);
        Assert.All(await store.UnfinishedAsync(), r => Assert.Equal(OutboundSmsStatus.Sent, r.Delivery!.Status));
        Assert.Equal(expected, await provider.GetMessageStatus(new SmsBridgeId(id)));
        Assert.True(queue.WithSends(new(true, "ok")).Up);
    }
}
