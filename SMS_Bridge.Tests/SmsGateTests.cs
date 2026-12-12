using System.Net;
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

public class SmsGateTests : IDisposable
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

    private SmsGateSmsProvider Provider() => new(new HttpClient(_phone), new(_config),
        new SmsReceivedHandler(SmsProviderType.SmsGate, new BridgeHealth(), directory: _dir.FullName));

    private static HttpRequest Hook(string id)
    {
        var request = new DefaultHttpContext().Request;
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = JsonSerializer.Serialize(new { id, deviceId = "phone", @event = "sms:received",
            payload = new { sender = "+6421000000", message = "YES", receivedAt = "2026-12-12T11:15:00+13:00" } });
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        request.Headers["X-Timestamp"] = time;
        request.Headers["X-Signature"] = Convert.ToHexString(HMACSHA256.HashData("test-key"u8, Encoding.UTF8.GetBytes(body + time)));
        return request;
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
            new PrincipleApiClient(new HttpClient(_phone), _config, new(_config)), new FrozenClock());
        await Queue().ProcessAsync();
        Assert.Equal(OutboundSmsStatus.AwaitingResult, (await store.UnfinishedAsync()).Single().Delivery!.Status);
        Assert.Equal(id, Assert.Single(_phone.Posts));
        await Queue().ProcessAsync();
        Assert.Equal(OutboundSmsStatus.Sent, (await store.UnfinishedAsync()).Single().Delivery!.Status);
        Assert.Single(_phone.Posts);
    }

    private class FrozenClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private sealed class Phone : HttpMessageHandler
    {
        public List<Guid> Posts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/message", request.RequestUri!.AbsolutePath);
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Posts.Add(doc.RootElement.GetProperty("id").GetGuid());
                throw new HttpRequestException("Response lost");
            }
            if (!Posts.Any(id => request.RequestUri!.AbsolutePath == $"/message/{id}"))
                return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"Sent"}""") };
        }
    }
}
