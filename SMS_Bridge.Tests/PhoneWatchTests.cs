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

    private readonly HashSet<string> _silent = [];

    private PhoneWatch Watch(IConfiguration? config = null) => new(new SmsGateSmsProvider(new HttpClient(_phone), new(_config),
        new SmsReceivedHandler(SmsProviderType.SmsGate, new BridgeHealth(), directory: _dir.FullName))
        { PingAsync = host => Task.FromResult(_silent.Contains(host) ? "TimedOut" : "42ms") }, new FrozenClock(), config ?? _config);

    [Fact]
    public async Task Logs_each_probe_like_ping_with_its_round_trip()
    {
        var watch = Watch();
        Assert.Matches(@"^icmp=42ms http=200 http_ms=\d+$", await watch.CheckAsync());

        _phone.Fail = new TaskCanceledException("Timed out");
        Assert.Matches(@"^icmp=42ms http=timeout http_ms=\d+$", await watch.CheckAsync());
        _phone.Fail = new HttpRequestException("Refused", new SocketException((int)SocketError.ConnectionRefused));
        Assert.Matches(@"^icmp=42ms http=ConnectionRefused http_ms=\d+$", await watch.CheckAsync());
        _phone.Fail = new HttpRequestException("No route to host", new SocketException((int)SocketError.HostUnreachable));
        Assert.Matches(@"^icmp=42ms http=HostUnreachable http_ms=\d+$", await watch.CheckAsync());

        _phone.Fail = null;
        Assert.Matches(@"^icmp=42ms http=200 http_ms=\d+$", await watch.CheckAsync());
    }

    [Fact]
    public async Task Auth_failure_is_distinct_from_a_network_failure()
    {
        _phone.WebhookStatus = System.Net.HttpStatusCode.Unauthorized;
        Assert.Matches(@"^icmp=42ms http=401 http_ms=\d+$", await Watch().CheckAsync());
    }

    [Fact]
    public async Task The_next_probe_runs_after_an_unexpected_exception()
    {
        var watch = Watch();
        _phone.Fail = new InvalidOperationException("Unexpected");
        Assert.Null(await watch.CheckAsync());

        _phone.Fail = new HttpRequestException("No route to host", new SocketException((int)SocketError.HostUnreachable));
        Assert.Matches(@"^icmp=42ms http=HostUnreachable http_ms=\d+$", await watch.CheckAsync());
    }

    [Fact]
    public async Task Each_wifi_control_is_pinged_and_logged_by_name()
    {
        var config = new ConfigurationBuilder().AddConfiguration(_config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Providers:SmsGate:WifiControls:roborock"] = "10.0.0.32",
            ["Providers:SmsGate:WifiControls:mocom"] = "10.0.0.150",
            ["Providers:SmsGate:WifiControls:unused"] = "",
        }).Build();
        var watch = Watch(config);
        Assert.Matches(@"^icmp=42ms http=200 http_ms=\d+ mocom=42ms roborock=42ms$", await watch.CheckAsync());

        _silent.Add("phone.test");
        _phone.Fail = new TaskCanceledException("Timed out");
        Assert.Matches(@"^icmp=TimedOut http=timeout http_ms=\d+ mocom=42ms roborock=42ms$", await watch.CheckAsync());

        _silent.Add("10.0.0.32");
        Assert.Matches(@"^icmp=TimedOut http=timeout http_ms=\d+ mocom=42ms roborock=TimedOut$", await watch.CheckAsync());
    }
}
