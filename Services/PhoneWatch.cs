using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    // Probes the phone's local API every minute and logs each result with its round trip, for
    // outage and latency statistics. Unreachable lines count the minutes in a row; the first
    // reachable line after them says how long the run lasted.
    public class PhoneWatch
    {
        private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

        private readonly SmsGateSmsProvider _gateway;
        private readonly TimeProvider _clock;
        private readonly ITimer _timer;
        private int _checking;
        private int _unreachableInARow;

        public PhoneWatch(ISmsProvider provider, TimeProvider clock)
        {
            _gateway = (SmsGateSmsProvider)provider;
            _clock = clock;
            _timer = _clock.CreateTimer(_ => _ = CheckAsync(), null, Every, Every);
        }

        // One probe. Runs on the timer; tests call it directly. Returns the line logged.
        public async Task<string?> CheckAsync()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return null;
            try
            {
                var started = _clock.GetTimestamp();
                var reachable = await _gateway.ReachableAsync();
                var ms = (int)_clock.GetElapsedTime(started).TotalMilliseconds;
                string line;
                if (reachable)
                {
                    line = _unreachableInARow == 0
                        ? $"Phone reachable in {ms} ms"
                        : $"Phone reachable in {ms} ms after {_unreachableInARow} min unreachable";
                    _unreachableInARow = 0;
                }
                else
                {
                    _unreachableInARow++;
                    line = $"Phone unreachable after {ms} ms, {_unreachableInARow} min in a row";
                }
                Logger.LogInfo(SmsProviderType.SmsGate, reachable ? "PhoneReachable" : "PhoneUnreachable", line);
                return line;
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
