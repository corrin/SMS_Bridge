using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SMS_Bridge.Models;
using SMS_Bridge.Services;
using SMS_Bridge.SmsProviders;
using Xunit;

namespace SMS_Bridge.Tests;

// The phone's message states as SMS Gateway for Android 1.79 reports them on GET /message/{id}.
public class SmsGateDeliveryTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly Phone _phone = new();
    private readonly Principle _principle = new();
    private readonly Clock _clock = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["BRIDGE_API_KEY"] = "test",
        ["Providers:SmsGate:Username"] = "user",
        ["Providers:SmsGate:Password"] = "password",
        ["Providers:SmsGate:Url"] = "https://phone.test",
        ["Providers:SmsGate:SigningKey"] = "test-key",
        ["QueueSettings:GiveUpAfterSendingHours"] = "4",
        ["Principle:Enabled"] = "true",
        ["Principle:API_KEY"] = "principle-key",
        ["Principle:WEBHOOK_SECRET"] = "secret",
    }).Build();
    private readonly PrincipleOutboundSmsStore _store;

    public SmsGateDeliveryTests() => _store = new PrincipleOutboundSmsStore(_config, _dir.FullName);

    public void Dispose() => _dir.Delete(true);

    private SmsQueueService Queue() => new(
        new SmsGateSmsProvider(new HttpClient(_phone), new(_config),
            new SmsReceivedHandler(SmsProviderType.SmsGate, new BridgeHealth(), directory: _dir.FullName), _clock),
        _config, new BridgeHealth(), _store,
        new PrincipleApiClient(new HttpClient(_principle), _config, new(_config)), _clock);

    private async Task Text()
    {
        Assert.True(await _store.AddAsync(new PrincipleOutboundSmsMapRecord(
            PrincipleMessageId: "msg-1", SmsBridgeId: Guid.NewGuid().ToString(), PatientPhoneNumber: "+6421000001",
            PatientId: "patient-1", PracticeId: "practice-1", Body: "Appointment reminder",
            ReceivedAt: _clock.Now, Delivery: new(OutboundSmsStatus.Pending))));
    }

    private static async Task Pass(SmsQueueService queue)
    {
        await queue.ProcessAsync();
        await queue.ReportAsync();
    }

    // Sends the text and lets the phone report it Sent.
    private async Task<SmsQueueService> Sent()
    {
        await Text();
        var queue = Queue();
        await Pass(queue);
        _phone.State = "Sent";
        await Pass(queue);
        Assert.Equal(["sent"], _principle.Statuses);
        return queue;
    }

    [Fact]
    public async Task Each_send_asks_the_carrier_for_a_delivery_report()
    {
        await Text();
        await Pass(Queue());
        Assert.Equal([true], _phone.DeliveryReportRequests);
    }

    [Fact]
    public async Task Principle_hears_sent_then_delivered()
    {
        var queue = await Sent();
        _phone.State = "Delivered";
        _clock.Now += TimeSpan.FromSeconds(59);
        await Pass(queue);
        Assert.Equal(["sent"], _principle.Statuses);

        _clock.Now += TimeSpan.FromSeconds(1);
        await Pass(queue);
        Assert.Equal(["sent", "delivered"], _principle.Statuses);
        Assert.Empty(await _store.UnfinishedAsync());
        Assert.Single(_phone.Posts);
    }

    [Fact]
    public async Task A_text_the_carrier_couldnt_deliver_is_failed_for_staff_and_not_resent()
    {
        var queue = await Sent();
        _phone.State = "Failed";
        _phone.Error = "Delivery result from SC +6421600600: 64";
        _clock.Now += TimeSpan.FromMinutes(5);
        await Pass(queue);

        Assert.Equal(["sent", "failed"], _principle.Statuses);
        var failed = Assert.Single(await _store.FailedAsync());
        Assert.Contains("SC +6421600600: 64", failed.Reason);
        _clock.Now += TimeSpan.FromHours(1);
        await Pass(queue);
        Assert.Single(_phone.Posts);
    }

    [Fact]
    public async Task Watching_survives_a_restart_and_stops_after_a_day_without_a_report()
    {
        await Sent();
        _clock.Now += TimeSpan.FromHours(2);
        var restarted = Queue();
        await Pass(restarted);
        Assert.NotNull(Assert.Single(await _store.UnfinishedAsync()).Delivery!.DeliveryCheckAt);

        _clock.Now += TimeSpan.FromHours(22);
        await Pass(restarted);
        Assert.Empty(await _store.UnfinishedAsync());
        Assert.Equal(["sent"], _principle.Statuses);
        Assert.Single(_phone.Posts);
    }

    [Fact]
    public async Task A_send_the_phone_rejects_is_retried_with_its_reason()
    {
        await Text();
        var queue = Queue();
        await Pass(queue);
        _phone.State = "Failed";
        _phone.Error = "Send result: RESULT_ERROR_NO_SERVICE";
        await Pass(queue);

        var delivery = Assert.Single(await _store.UnfinishedAsync()).Delivery!;
        Assert.Equal(OutboundSmsStatus.Pending, delivery.Status);
        Assert.Contains("RESULT_ERROR_NO_SERVICE", delivery.LastError);
        Assert.Empty(_principle.Statuses);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-14T10:00:00+13:00").ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private sealed class Phone : HttpMessageHandler
    {
        public List<Guid> Posts { get; } = [];
        public List<bool> DeliveryReportRequests { get; } = [];
        public string State = "Processed";
        public string? Error;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Posts.Add(doc.RootElement.GetProperty("id").GetGuid());
                DeliveryReportRequests.Add(doc.RootElement.GetProperty("withDeliveryReport").GetBoolean());
                return new(HttpStatusCode.Accepted);
            }
            if (!Posts.Any(id => request.RequestUri!.AbsolutePath == $"/message/{id}"))
                return new(HttpStatusCode.NotFound);
            var body = JsonSerializer.Serialize(new
            {
                state = State,
                recipients = new[] { new { phoneNumber = "+6421000001", state = State, error = Error } }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed class Principle : HttpMessageHandler
    {
        public List<string> Statuses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Statuses.Add(doc.RootElement.GetProperty("status").GetString()!);
            return new(HttpStatusCode.OK);
        }
    }
}
