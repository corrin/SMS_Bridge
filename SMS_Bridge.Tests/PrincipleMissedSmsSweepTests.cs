using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SMS_Bridge.Models;
using SMS_Bridge.Services;
using SMS_Bridge.SmsProviders;
using Xunit;

namespace SMS_Bridge.Tests;

public class PrincipleMissedSmsSweepTests : IDisposable
{
    private const string Secret = "test-webhook-secret";
    private const string AppointmentsPath = "/v1/appointments";
    private static readonly TimeZoneInfo Nz = TimeZoneInfo.FindSystemTimeZoneById("New Zealand Standard Time");

    private readonly string _storeDir = Path.Combine(Path.GetTempPath(), "sms-bridge-tests", Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _config;
    private readonly PrincipleOutboundSmsStore _store;
    private readonly FakeClock _clock = new() { Now = NzTime(2026, 12, 12, 11, 41) };
    private readonly FakeProvider _provider = new();
    private readonly FakePrinciple _principle = new();
    private readonly PrincipleApiClient _principleApi;
    private readonly SmsQueueService _queue;
    private readonly PrincipleMissedSmsSweep _sweep;

    public PrincipleMissedSmsSweepTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BRIDGE_API_KEY"] = "bridge-key",
            ["Principle:Enabled"] = "true",
            ["Principle:API_KEY"] = "principle-key",
            ["Principle:WEBHOOK_SECRET"] = Secret,
            ["Principle:PracticeIds:0"] = "practice-1",
            ["Principle:CacheTtlDays"] = "7",
            ["Principle:MissedSmsMaxAgeHours"] = "12",
            ["QueueSettings:GiveUpAfterSendingHours"] = "4",
        }).Build();
        _store = new PrincipleOutboundSmsStore(_config, _storeDir);
        _principleApi = new PrincipleApiClient(new HttpClient(_principle), _config, new SMS_Bridge.Services.Configuration(_config));
        _queue = new SmsQueueService(_provider, _config, new BridgeHealth(), _store, _principleApi, _clock);
        _sweep = new PrincipleMissedSmsSweep(_principleApi, _store, _queue, _config, _clock);
    }

    public void Dispose()
    {
        if (Directory.Exists(_storeDir)) Directory.Delete(_storeDir, recursive: true);
    }

    private static DateTimeOffset NzTime(int year, int month, int day, int hour, int minute)
    {
        var local = new DateTime(year, month, day, hour, minute, 0);
        return new DateTimeOffset(local, Nz.GetUtcOffset(local));
    }

    private static string Appointment(string patientId) =>
        $$"""{"id":"appt-{{Guid.NewGuid():N}}","patientId":"{{patientId}}"}""";

    private static string Sms(string id, string patientId, DateTimeOffset createdAt, string status = "pending", string direction = "outbound") =>
        $$"""
        {"id":"{{id}}","body":"Appointment reminder","createdAt":"{{createdAt.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}}","direction":"{{direction}}",
         "patientId":"{{patientId}}","patientPhoneNumber":"+6421000001","practiceId":"practice-1","practicePhoneNumber":"+6421999999",
         "status":"{{status}}","updatedAt":"{{createdAt.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}}"}
        """;

    private static string SmsPath(string patientId) => $"/v1/patients/{patientId}/sms-messages";

    // Runs the queue the way its timer does: a pass to send, then a pass to report to Principle.
    private async Task RunQueue()
    {
        await _queue.ProcessAsync();
        await _queue.ReportAsync();
    }

    [Fact]
    public async Task A_recent_pending_text_the_bridge_missed_is_sent_once()
    {
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("patient-1"), Appointment("patient-1") } };
        _principle.Pages[SmsPath("patient-1")] = new() { new()
        {
            Sms("missed", "patient-1", _clock.Now - TimeSpan.FromHours(3)),
            Sms("sent-earlier", "patient-1", _clock.Now - TimeSpan.FromHours(5), status: "sent"),
        } };

        await _sweep.SweepAsync();
        await RunQueue();
        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Single(_provider.Sends);
        Assert.Equal($"{SmsPath("patient-1")}/missed/status sent", Assert.Single(_principle.Patches));
        Assert.Equal(2, _principle.Gets.Count(g => g.StartsWith(SmsPath("patient-1"))));
        Assert.Empty(await _store.FailedAsync());
    }

    [Fact]
    public async Task A_missed_text_past_the_give_up_time_but_within_the_age_limit_is_sent()
    {
        _clock.Now = NzTime(2026, 12, 12, 14, 16);
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("patient-1") } };
        _principle.Pages[SmsPath("patient-1")] = new() { new()
        {
            Sms("missed", "patient-1", NzTime(2026, 12, 12, 8, 30)),
        } };

        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Single(_provider.Sends);
        Assert.Equal($"{SmsPath("patient-1")}/missed/status sent", Assert.Single(_principle.Patches));
        Assert.Empty(await _store.FailedAsync());
    }

    [Fact]
    public async Task Texts_the_store_knows_or_too_old_to_judge_are_ignored()
    {
        Assert.True(await _store.AddAsync(new PrincipleOutboundSmsMapRecord(
            PrincipleMessageId: "known",
            SmsBridgeId: Guid.NewGuid().ToString(),
            PatientPhoneNumber: "+6421000001",
            PatientId: "patient-1",
            PracticeId: "practice-1",
            Body: "Appointment reminder",
            ReceivedAt: _clock.Now - TimeSpan.FromHours(1),
            Delivery: new OutboundDelivery(OutboundSmsStatus.Sent, FinishedAt: _clock.Now, PrincipleReported: true))));
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("patient-1") } };
        _principle.Pages[SmsPath("patient-1")] = new() { new()
        {
            Sms("known", "patient-1", _clock.Now - TimeSpan.FromHours(1)),
            Sms("before-the-store-remembers", "patient-1", _clock.Now - TimeSpan.FromDays(8)),
            Sms("inbound", "patient-1", _clock.Now - TimeSpan.FromHours(1), direction: "inbound"),
        } };

        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Empty(_provider.Sends);
        Assert.Empty(_principle.Patches);
        Assert.Empty(await _store.FailedAsync());
    }

    [Fact]
    public async Task A_text_found_too_late_is_given_up_on_and_reported_failed()
    {
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("patient-1") } };
        _principle.Pages[SmsPath("patient-1")] = new() { new() { Sms("stale", "patient-1", _clock.Now - TimeSpan.FromHours(13)) } };

        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Empty(_provider.Sends);
        var failed = Assert.Single(await _store.FailedAsync());
        Assert.Equal("stale", failed.PrincipleMessageId);
        Assert.Equal("patient-1", failed.PatientId);
        Assert.Contains("12 hour limit", failed.Reason);
        Assert.Equal($"{SmsPath("patient-1")}/stale/status failed", Assert.Single(_principle.Patches));

        await _sweep.SweepAsync();
        await RunQueue();
        Assert.Single(await _store.FailedAsync());
        Assert.Single(_principle.Patches);
    }

    [Fact]
    public async Task A_webhook_racing_the_sweep_for_one_text_sends_it_once()
    {
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("patient-1") } };
        _principle.Pages[SmsPath("patient-1")] = new() { new() { Sms("raced", "patient-1", _clock.Now - TimeSpan.FromMinutes(2)) } };
        var webhook = new PrincipleWebhookService(
            new SMS_Bridge.Services.Configuration(_config), _principleApi, _store, _queue, new BridgeHealth());
        var body = """
            {"eventType":"message.created","timestamp":"2026-12-11T22:39:00Z","data":{
              "id":"raced","body":"Appointment reminder","direction":"outbound","status":"pending",
              "patientId":"patient-1","practiceId":"practice-1","patientPhoneNumber":"+6421000001","practicePhoneNumber":"+6421999999"}}
            """;

        using var start = new ManualResetEventSlim();
        var racers = new[]
        {
            Task.Run(async () => { start.Wait(); await webhook.HandleAsync(SignedRequest(body)); }),
            Task.Run(async () => { start.Wait(); await _sweep.SweepAsync(); }),
        };
        start.Set();
        await Task.WhenAll(racers);
        await RunQueue();
        await RunQueue();

        Assert.Single(_provider.Sends);
    }

    [Fact]
    public async Task Every_page_of_appointments_and_texts_is_read()
    {
        _principle.Pages[AppointmentsPath] = new()
        {
            Enumerable.Range(0, 100).Select(_ => Appointment("patient-1")).ToList(),
            new() { Appointment("patient-2") },
        };
        _principle.Pages[SmsPath("patient-1")] = new() { new() };
        _principle.Pages[SmsPath("patient-2")] = new()
        {
            Enumerable.Range(0, 100).Select(i => Sms($"old-{i}", "patient-2", _clock.Now - TimeSpan.FromDays(30), status: "delivered")).ToList(),
            new() { Sms("on-page-two", "patient-2", _clock.Now - TimeSpan.FromHours(1)) },
        };

        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Single(_provider.Sends);
        Assert.Equal($"{SmsPath("patient-2")}/on-page-two/status sent", Assert.Single(_principle.Patches));
        var appointmentGets = _principle.Gets.Where(g => g.StartsWith(AppointmentsPath)).ToList();
        Assert.Equal(2, appointmentGets.Count);
        Assert.Contains("practiceId=practice-1", appointmentGets[0]);
        Assert.Contains("from=2026-12-04T22%3A41%3A00Z", appointmentGets[0]);
        Assert.Contains("to=2027-01-10T22%3A41%3A00Z", appointmentGets[0]);
        Assert.Contains("offsetId=1", appointmentGets[1]);
        Assert.Equal(2, _principle.Gets.Count(g => g.StartsWith(SmsPath("patient-2")) && g.Contains("direction=outbound")));
    }

    [Fact]
    public async Task A_patient_whose_texts_cant_be_read_doesnt_stop_the_sweep()
    {
        _principle.Pages[AppointmentsPath] = new() { new() { Appointment("broken"), Appointment("patient-2") } };
        _principle.Failing.Add(SmsPath("broken"));
        _principle.Pages[SmsPath("patient-2")] = new() { new() { Sms("missed", "patient-2", _clock.Now - TimeSpan.FromHours(1)) } };

        await _sweep.SweepAsync();
        await RunQueue();

        Assert.Single(_provider.Sends);
    }

    private static HttpRequest SignedRequest(string body)
    {
        var timestamp = "1765492740";
        var signature = Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}")))
            .ToLowerInvariant();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers["X-Principle-Signature"] = signature;
        context.Request.Headers["X-Principle-Timestamp"] = timestamp;
        return context.Request;
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;

        // Tests run each pass themselves.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NoTimer();

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeProvider : ISmsProvider
    {
        public List<SmsBridgeId> Sends { get; } = new();

        public bool ReportsSendOutcome => false;
        public event Action<SmsBridgeId, SmsStatus> SendOutcome { add { } remove { } }
        public string? SendBlockedReason() => null;

        public Task<(IResult Result, SmsBridgeId smsBridgeId)> SendSms(SendSmsRequest request, SmsBridgeId smsBridgeId)
        {
            lock (Sends) Sends.Add(smsBridgeId);
            return Task.FromResult((Results.Ok() as IResult, smsBridgeId));
        }

        public Task<SmsStatus> GetMessageStatus(SmsBridgeId smsBridgeId) => Task.FromResult(SmsStatus.Pending);
        public ProviderMessageId? GetProviderMessageID(SmsBridgeId smsBridgeId) => null;
        public Task<IEnumerable<ReceiveSmsRequest>> GetReceivedMessages() => Task.FromResult(Enumerable.Empty<ReceiveSmsRequest>());
        public Task<DeleteMessageResponse> DeleteReceivedMessage(SmsBridgeId smsBridgeId) => throw new NotSupportedException();
        public Task<IEnumerable<MessageStatusRecord>> GetRecentMessageStatuses() => Task.FromResult(Enumerable.Empty<MessageStatusRecord>());
    }

    // Serves list pages by path; a page's nextOffsetId is the next page's index, absent on the
    // last page. Records each GET as its path and query, and each status update as "<path> <status>".
    private sealed class FakePrinciple : HttpMessageHandler
    {
        public Dictionary<string, List<List<string>>> Pages { get; } = new();
        public HashSet<string> Failing { get; } = new();
        public List<string> Gets { get; } = new();
        public List<string> Patches { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("principle-key", request.Headers.GetValues("X-API-Key").Single());
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Patch)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var status = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("status").GetString();
                lock (Patches) Patches.Add($"{path} {status}");
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
            }

            lock (Gets) Gets.Add(request.RequestUri.PathAndQuery);
            if (Failing.Contains(path))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            else
            {
                // Happy case handled below
            }

            var pages = Pages[path];
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            Assert.Equal("100", query["limit"]);
            var index = query["offsetId"] is { } offsetId ? int.Parse(offsetId) : 0;
            var meta = index + 1 < pages.Count
                ? $$"""{"limit":100,"total":{{pages[index].Count}},"nextOffsetId":"{{index + 1}}"}"""
                : $$"""{"limit":100,"total":{{pages[index].Count}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"data":[{{string.Join(",", pages[index])}}],"meta":{{meta}}}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
