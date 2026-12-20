using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SMS_Bridge.Models;
using Xunit;

namespace SMS_Bridge.Tests;

internal sealed class AuditTrace
{
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SMS_Bridge", "od_logs")).FullName;
    public readonly string Id = Guid.NewGuid().ToString("N");

    public HttpRequest Tag(HttpRequest request)
    {
        request.HttpContext.TraceIdentifier = Id;
        return request;
    }

    public IEnumerable<LogEntry> Entries()
    {
        var path = Path.Combine(_directory, $"SMS_Log_{DateTime.Now:yyyyMMdd}.log");
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        while (reader.ReadLine() is { } line)
            if (line.Contains(Id)) yield return JsonSerializer.Deserialize<LogEntry>(line)!;
    }
}

public partial class SmsGateTests
{
    [Fact]
    public async Task Repeated_auth_failures_do_not_hide_signed_rejections()
    {
        var trace = new AuditTrace();
        var clock = new FrozenClock();
        var gateway = Provider(clock);
        for (var i = 0; i < 3; i++)
        {
            if (i == 2) clock.Now = clock.Now.AddMinutes(1);
            var request = trace.Tag(Hook("test"));
            request.Headers["X-Signature"] = new string('0', 64);
            Assert.Equal(401, ((IStatusCodeHttpResult)await gateway.ReceiveAsync(request)).StatusCode);
        }
        var signed = trace.Tag(Hook("test", sender: "", message: "private"));
        Assert.Equal(400, ((IStatusCodeHttpResult)await gateway.ReceiveAsync(signed)).StatusCode);
        var entries = trace.Entries().ToArray();
        Assert.All(entries, e => Assert.Equal("SmsGateWebhookRejected", e.EventType));
        Assert.Equal(new[] {
            $"reason=signature_mismatch trace={trace.Id} suppressed=0",
            $"reason=signature_mismatch trace={trace.Id} suppressed=1",
            $"reason=invalid_event_or_payload trace={trace.Id}"
        }, entries.Select(e => e.Details));
    }

    [Fact]
    public async Task Inbox_failure_records_the_receipt_without_message_data()
    {
        var trace = new AuditTrace();
        var gateway = Provider();
        File.WriteAllText(Path.Combine(_dir.FullName, "receipts"), "");
        await Assert.ThrowsAsync<IOException>(() => gateway.ReceiveAsync(trace.Tag(Hook("test"))));
        var entry = Assert.Single(trace.Entries());
        Assert.Equal("SmsGateWebhookFailed", entry.EventType);
        Assert.Equal($"reason=inbox trace={trace.Id}", entry.Details);
        Assert.DoesNotContain(Guid.Empty.ToString(), entry.SMSBridgeID);
    }
}

public partial class PrincipleWebhookDedupeTests
{
    [Fact]
    public async Task Failed_claim_logs_the_bridge_id_and_preserves_the_error()
    {
        var trace = new AuditTrace();
        File.WriteAllText(_storeDir, "");
        try
        {
            await Assert.ThrowsAsync<IOException>(() => _webhook.HandleAsync(trace.Tag(SignedRequest(PendingMessage()))));
            var entry = Assert.Single(trace.Entries());
            Assert.Equal("PrincipleWebhookFailed", entry.EventType);
            Assert.Equal($"reason=outbound_handoff trace={trace.Id}", entry.Details);
            Assert.DoesNotContain(Guid.Empty.ToString(), entry.SMSBridgeID);
        }
        finally { File.Delete(_storeDir); }
    }
}
