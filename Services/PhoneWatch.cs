using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    public sealed class PhoneWatch : IDisposable
    {
        private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

        private readonly SmsGateSmsProvider _gateway;
        private readonly ITimer _timer;
        private int _checking;

        public PhoneWatch(ISmsProvider provider, TimeProvider clock)
        {
            _gateway = (SmsGateSmsProvider)provider;
            _timer = clock.CreateTimer(_ => _ = CheckAsync(), null, Every, Every);
        }

        public void Dispose() => _timer.Dispose();
        public async Task<string?> CheckAsync()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return null;
            try
            {
                var details = await _gateway.ProbeAsync();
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
