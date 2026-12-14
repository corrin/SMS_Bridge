using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    // Probes the phone's local API every minute for outage and latency statistics, logging one
    // PhoneProbe event per probe with details like ping's: "reply time=84ms", "timeout time=5003ms",
    // "refused time=12ms" or "unreachable time=40ms". Consecutive non-reply lines are minutes in a row.
    public class PhoneWatch
    {
        private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

        private readonly SmsGateSmsProvider _gateway;
        private readonly TimeProvider _clock;
        private readonly ITimer _timer;
        private int _checking;

        public PhoneWatch(ISmsProvider provider, TimeProvider clock)
        {
            _gateway = (SmsGateSmsProvider)provider;
            _clock = clock;
            _timer = _clock.CreateTimer(_ => _ = CheckAsync(), null, Every, Every);
        }

        // One probe. Runs on the timer; tests call it directly. Returns the details logged.
        public async Task<string?> CheckAsync()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return null;
            try
            {
                var started = _clock.GetTimestamp();
                var result = await _gateway.ProbeAsync();
                var details = $"{result} time={(int)_clock.GetElapsedTime(started).TotalMilliseconds}ms";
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
