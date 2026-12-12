using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    // Principle delivers each outbound text to the bridge once, by webhook, and never retries, so a
    // text created while the bridge is down stays pending in Principle. Principle has no
    // practice-wide list of texts, so the sweep reads the texts of every patient with an appointment
    // from LookBack ago to LookAhead from now, and takes up the pending ones the store doesn't know.
    // A text found more than Principle:MissedSmsMaxAgeHours after Principle created it is given up
    // on instead of sent: a late reminder is worse than none.
    public class PrincipleMissedSmsSweep
    {
        private static readonly TimeSpan FirstAfter = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan LookBack = TimeSpan.FromDays(7);
        private static readonly TimeSpan LookAhead = TimeSpan.FromDays(30);

        private readonly PrincipleApiClient _principleApi;
        private readonly PrincipleOutboundSmsStore _store;
        private readonly SmsQueueService _queue;
        private readonly TimeProvider _clock;
        private readonly TimeSpan _maxAge;
        // The store forgets handled texts after CacheTtlDays, so an older pending text may be one
        // the bridge already took.
        private readonly TimeSpan _storeRemembers;
        private readonly ITimer _timer;
        private int _sweeping;

        public PrincipleMissedSmsSweep(
            PrincipleApiClient principleApi,
            PrincipleOutboundSmsStore store,
            SmsQueueService queue,
            IConfiguration configuration,
            TimeProvider clock)
        {
            _principleApi = principleApi;
            _store = store;
            _queue = queue;
            _clock = clock;
            var options = configuration.GetSection("Principle").Get<PrincipleOptions>()!;
            _maxAge = TimeSpan.FromHours(options.MissedSmsMaxAgeHours);
            _storeRemembers = TimeSpan.FromDays(options.CacheTtlDays);
            _timer = _clock.CreateTimer(_ => _ = SweepAsync(), null, FirstAfter, Every);
        }

        // One sweep. Runs on the timer; tests call it directly.
        public async Task SweepAsync()
        {
            if (Interlocked.Exchange(ref _sweeping, 1) == 1)
                return;
            else
            {
                // Happy case handled below
            }

            try
            {
                await SweepPracticesAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError(
                    provider: SmsProviderType.JustRemotePhone,
                    eventType: "PrincipleMissedSmsSweepFailed",
                    details: $"Missed Principle text sweep failed: {ex}");
            }
            finally
            {
                Volatile.Write(ref _sweeping, 0);
            }
        }

        private async Task SweepPracticesAsync()
        {
            var now = _clock.GetUtcNow();
            var oldest = now - (_storeRemembers < LookBack ? _storeRemembers : LookBack);

            var patientIds = new HashSet<string>();
            var unreadable = 0;
            foreach (var practiceId in _principleApi.PracticeIds)
            {
                try
                {
                    var appointments = await _principleApi.ListAppointmentsAsync(practiceId, now - LookBack, now + LookAhead);
                    patientIds.UnionWith(appointments.Where(a => !string.IsNullOrEmpty(a.PatientId)).Select(a => a.PatientId!));
                }
                catch (Exception ex)
                {
                    unreadable++;
                    Logger.LogWarning(
                        provider: SmsProviderType.JustRemotePhone,
                        eventType: "PrincipleMissedSmsSweep",
                        details: $"Couldn't list appointments for practice {practiceId}, skipping it: {ex.Message}");
                }
            }

            var queued = 0;
            var gaveUp = 0;
            foreach (var patientId in patientIds)
            {
                try
                {
                    foreach (var message in await _principleApi.ListOutboundSmsMessagesAsync(patientId))
                    {
                        var taken = await TakeIfMissedAsync(patientId, message, now, oldest);
                        if (taken == OutboundSmsStatus.Pending) queued++;
                        else if (taken == OutboundSmsStatus.Failed) gaveUp++;
                        else
                        {
                            // Not missed
                        }
                    }
                }
                catch (Exception ex)
                {
                    unreadable++;
                    Logger.LogWarning(
                        provider: SmsProviderType.JustRemotePhone,
                        eventType: "PrincipleMissedSmsSweep",
                        details: $"Couldn't check texts for patient {patientId}, skipping them: {ex.Message}");
                }
            }

            Logger.LogInfo(
                provider: SmsProviderType.JustRemotePhone,
                eventType: "PrincipleMissedSmsSweep",
                details: $"Checked {patientIds.Count} patients' texts: {queued} missed text(s) queued, {gaveUp} given up as too old, {unreadable} practice(s) or patient(s) unreadable");
        }

        // Pending when the missed text is queued, Failed when it is given up on, null when it isn't missed.
        private async Task<OutboundSmsStatus?> TakeIfMissedAsync(string patientId, PrincipleSmsMessage message, DateTimeOffset now, DateTimeOffset oldest)
        {
            if (!string.Equals(message.Direction, "outbound", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(message.Status, "pending", StringComparison.OrdinalIgnoreCase)
                || message.CreatedAt < oldest)
            {
                return null;
            }
            else
            {
                // Happy case handled below
            }

            if (string.IsNullOrWhiteSpace(message.PatientPhoneNumber)
                || string.IsNullOrWhiteSpace(message.Body)
                || string.IsNullOrWhiteSpace(message.PracticeId))
            {
                Logger.LogWarning(
                    provider: SmsProviderType.JustRemotePhone,
                    eventType: "PrincipleMissedSmsSweep",
                    details: $"Pending Principle message {message.Id} is missing required fields (phone={message.PatientPhoneNumber}, body={(message.Body != null ? "present" : "missing")}, practiceId={message.PracticeId})");
                return null;
            }
            else
            {
                // Happy case handled below
            }

            var tooOld = now - message.CreatedAt > _maxAge;
            var reason = $"missed while the bridge was down and found {(now - message.CreatedAt).TotalHours:0.#} hours after Principle created it, over the {_maxAge.TotalHours:0.#} hour limit";
            var smsBridgeId = new SmsBridgeId(Guid.NewGuid());
            // ReceivedAt is Principle's creation time, so a text missed overnight waits for sending
            // hours, and its sending hours before giving up count from RecoveredAt, when it was found.
            var record = new PrincipleOutboundSmsMapRecord(
                PrincipleMessageId: message.Id,
                SmsBridgeId: smsBridgeId.Value.ToString(),
                PatientPhoneNumber: message.PatientPhoneNumber,
                PatientId: message.PatientId ?? patientId,
                PracticeId: message.PracticeId,
                Body: message.Body,
                ReceivedAt: message.CreatedAt,
                PracticePhoneNumber: message.PracticePhoneNumber,
                RecoveredAt: now,
                Delivery: tooOld
                    ? new OutboundDelivery(OutboundSmsStatus.Failed, FinishedAt: now, LastError: reason)
                    : new OutboundDelivery(OutboundSmsStatus.Pending)
            );

            // The same claim as the webhook's, so a webhook arriving now can't send it twice.
            if (!await _store.AddAsync(record))
                return null;
            else
            {
                // Happy case handled below
            }

            if (tooOld)
            {
                _queue.ReportPrincipleFailed(record);
                Logger.LogError(
                    provider: SmsProviderType.JustRemotePhone,
                    eventType: "PrincipleMissedSmsTooOld",
                    SMSBridgeID: smsBridgeId,
                    details: $"Gave up on missed Principle message {message.Id} to {message.PatientPhoneNumber} (patient {record.PatientId}): {reason}");
                return OutboundSmsStatus.Failed;
            }
            else
            {
                _queue.QueuePrinciple(record);
                Logger.LogInfo(
                    provider: SmsProviderType.JustRemotePhone,
                    eventType: "PrincipleMissedSmsQueued",
                    SMSBridgeID: smsBridgeId,
                    details: $"Queued missed Principle message {message.Id} to {message.PatientPhoneNumber}, created {SendWindow.PracticeTime(message.CreatedAt):yyyy-MM-dd HH:mm}");
                return OutboundSmsStatus.Pending;
            }
        }
    }
}
