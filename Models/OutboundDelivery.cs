namespace SMS_Bridge.Models
{
    public enum OutboundSmsStatus
    {
        Pending,         // Waiting to be handed to the phone
        AwaitingResult,  // Handed to the phone; its send result hasn't arrived
        Sent,            // Accepted by the network; DeliveredAt is set once the carrier confirms delivery
        Failed           // Given up on, or the carrier reported it undelivered; listed by /smsgateway/failed-sms until a later text to the number goes out
    }

    public record OutboundDelivery(
        OutboundSmsStatus Status,
        int Attempts = 0,
        int Timeouts = 0,
        DateTimeOffset? NextAttemptAt = null,
        DateTimeOffset? FinishedAt = null,
        string? LastError = null,
        bool PrincipleReported = false,
        DateTimeOffset? SentAt = null,
        int GatewayAttempt = 0,
        DateTimeOffset? DeliveredAt = null,
        // When to next ask the phone whether a Sent text was delivered; null once nothing more is expected.
        DateTimeOffset? DeliveryCheckAt = null
    );

    public record FailedSms(
        string PrincipleMessageId,
        string? PatientId,
        string PatientPhoneNumber,
        DateTime ReceivedAt,
        DateTime FailedAt,
        int Attempts,
        string Reason
    );

    public record FailedSmsResponse(List<FailedSms> Failed);
}
