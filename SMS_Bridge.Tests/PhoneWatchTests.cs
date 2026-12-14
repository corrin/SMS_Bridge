using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using SMS_Bridge.Models;
using SMS_Bridge.Services;
using SMS_Bridge.SmsProviders;
using Xunit;

namespace SMS_Bridge.Tests;

public class PhoneWatchTests : IDisposable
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
    }).Build();

    public void Dispose() => _dir.Delete(true);

    private PhoneWatch Watch() => new(new SmsGateSmsProvider(new HttpClient(_phone), new(_config),
        new SmsReceivedHandler(SmsProviderType.SmsGate, new BridgeHealth(), directory: _dir.FullName)), new FrozenClock());

    [Fact]
    public async Task Logs_each_probe_like_ping_with_its_round_trip()
    {
        var watch = Watch();
        Assert.Matches(@"^reply time=\d+ms$", await watch.CheckAsync());

        _phone.Fail = new TaskCanceledException("Timed out");
        Assert.Matches(@"^timeout time=\d+ms$", await watch.CheckAsync());
        _phone.Fail = new HttpRequestException("Refused", new SocketException((int)SocketError.ConnectionRefused));
        Assert.Matches(@"^refused time=\d+ms$", await watch.CheckAsync());
        _phone.Fail = new HttpRequestException("No route to host", new SocketException((int)SocketError.HostUnreachable));
        Assert.Matches(@"^unreachable time=\d+ms$", await watch.CheckAsync());

        _phone.Fail = null;
        Assert.Matches(@"^reply time=\d+ms$", await watch.CheckAsync());
    }

    [Fact]
    public async Task Any_answer_from_the_phone_is_a_reply()
    {
        _phone.HasPing = false;
        Assert.Matches(@"^reply time=\d+ms$", await Watch().CheckAsync());
    }

    [Fact]
    public async Task A_failed_probe_is_logged_and_the_next_probe_still_runs()
    {
        var watch = Watch();
        _phone.Fail = new InvalidOperationException("Unexpected");
        Assert.Null(await watch.CheckAsync());

        _phone.Fail = new HttpRequestException("No route to host");
        Assert.Matches(@"^unreachable time=\d+ms$", await watch.CheckAsync());
    }
}
