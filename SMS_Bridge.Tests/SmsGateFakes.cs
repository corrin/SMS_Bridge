using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SMS_Bridge.Tests;

// Time stands still unless a test moves it; timers never fire.
internal class FrozenClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T06:59:00+13:00").ToUniversalTime();
    public override DateTimeOffset GetUtcNow() => Now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}

// The SMSGate phone's local API: both webhooks registered, every send's response lost.
internal sealed class Phone : HttpMessageHandler
{
    public List<Guid> Posts { get; } = [];
    public HttpStatusCode WebhookStatus = HttpStatusCode.OK;
    public string State = "Sent";
    public bool HasPing = true;
    public Exception? Fail;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (Fail != null) throw Fail;
        Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        if (request.RequestUri!.AbsolutePath == "/webhooks")
        {
            var events = HasPing ? new[] { "sms:received", "system:ping" } : new[] { "sms:received" };
            return new(WebhookStatus) { Content = JsonContent.Create(events.Select(e =>
                new { @event = e, url = "https://office.massey-smiles.co.nz/smsgateway/webhooks/smsgate" })) };
        }
        if (request.Method == HttpMethod.Post)
        {
            Assert.Equal("/message", request.RequestUri!.AbsolutePath);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Posts.Add(doc.RootElement.GetProperty("id").GetGuid());
            throw new HttpRequestException("Response lost");
        }
        if (!Posts.Any(id => request.RequestUri!.AbsolutePath == $"/message/{id}"))
            return new(HttpStatusCode.NotFound);
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = State }) };
    }
}
