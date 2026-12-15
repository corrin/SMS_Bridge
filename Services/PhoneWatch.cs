using Microsoft.Extensions.Configuration;
using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    public sealed class PhoneWatch : IDisposable
    {
        private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

        private readonly SmsGateSmsProvider _gateway;
        private readonly KeyValuePair<string, string>[] _wifiControls;
        private readonly ITimer _timer;
        private int _checking;

        // Wi-Fi controls are other always-on devices on the phone's Wi-Fi. When the phone
        // stops answering, controls that also stop point at the Wi-Fi, not the phone.
        public PhoneWatch(ISmsProvider provider, TimeProvider clock, IConfiguration config)
        {
            _gateway = (SmsGateSmsProvider)provider;
            _wifiControls = config.GetSection("Providers:SmsGate:WifiControls").GetChildren()
                .Where(c => !string.IsNullOrWhiteSpace(c.Value))
                .Select(c => KeyValuePair.Create(c.Key, c.Value!)).ToArray();
            _timer = clock.CreateTimer(_ => _ = CheckAsync(), null, Every, Every);
        }

        public void Dispose() => _timer.Dispose();
        public async Task<string?> CheckAsync()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return null;
            try
            {
                var controls = _wifiControls.Select(async c => $"{c.Key}={await _gateway.PingAsync(c.Value)}").ToArray();
                var details = string.Join(' ', [await _gateway.ProbeAsync(), .. await Task.WhenAll(controls)]);
                Logger.LogInfo(SmsProviderType.SmsGate, "PhoneProbe", details);
                return details;
            }
            catch (Exception ex)
            {
                Logger.LogError(SmsProviderType.SmsGate, "PhoneWatchFailed", $"Phone probe failed: {ex}");
                return null;
            }
            finally
            {
                Volatile.Write(ref _checking, 0);
            }
        }
    }
}
