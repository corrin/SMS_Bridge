using System.Text.Json.Serialization;

namespace SMS_Bridge.Models
{
    public class PrincipleOptions
    {
        public bool Enabled { get; set; } = false;
        public string ApiBaseUrl { get; set; } = "https://api.principle.dental";
        public string[] PracticeIds { get; set; } = Array.Empty<string>();
        public int CacheTtlDays { get; set; } = 7;
        // A missed text found later than this after Principle created it is given up on, not sent.
        public int MissedSmsMaxAgeHours { get; set; } = 12;
    }

    public record PrincipleWebhookPayload(
        [property: JsonPropertyName("eventType")] string EventType,
        [property: JsonPropertyName("timestamp")] DateTime Timestamp,
        [property: JsonPropertyName("data")] PrincipleSmsMessageData? Data
    );

    public record PrincipleSmsMessageData(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("direction")] string? Direction,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("patientId")] string? PatientId,
        [property: JsonPropertyName("practiceId")] string? PracticeId,
        [property: JsonPropertyName("patientPhoneNumber")] string? PatientPhoneNumber,
        [property: JsonPropertyName("practicePhoneNumber")] string? PracticePhoneNumber
    );

    public record PrincipleSmsMessageCreate(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("direction")] string Direction,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("practiceId")] string PracticeId
    );

    public record PrinciplePatientSearchResponse(
        [property: JsonPropertyName("data")] List<PrinciplePatient> Data
    );

    public record PrinciplePatient(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("practiceId")] string? PracticeId
    );

    // A list response. meta.nextOffsetId is absent on the last page; an offsetId Principle can't
    // place is ignored and answers the first page again.
    public record PrinciplePage<T>(
        [property: JsonPropertyName("data")] List<T> Data,
        [property: JsonPropertyName("meta")] PrinciplePageMeta? Meta
    );

    public record PrinciplePageMeta(
        [property: JsonPropertyName("nextOffsetId")] string? NextOffsetId
    );

    public record PrincipleAppointment(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("patientId")] string? PatientId
    );

    public record PrincipleSmsMessage(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
        [property: JsonPropertyName("direction")] string? Direction,
        [property: JsonPropertyName("patientId")] string? PatientId,
        [property: JsonPropertyName("patientPhoneNumber")] string? PatientPhoneNumber,
        [property: JsonPropertyName("practiceId")] string? PracticeId,
        [property: JsonPropertyName("practicePhoneNumber")] string? PracticePhoneNumber,
        [property: JsonPropertyName("status")] string? Status
    );

    public record PrincipleSmsMessageStatusUpdate(
        [property: JsonPropertyName("status")] string Status
    );

    // Delivery is null on records stored before the bridge tracked sending; those are never resent.
    public record PrincipleOutboundSmsMapRecord(
        string PrincipleMessageId,
        string SmsBridgeId,
        string PatientPhoneNumber,
        string? PatientId,
        string PracticeId,
        string Body,
        DateTimeOffset ReceivedAt,
        string? PracticePhoneNumber = null,
        OutboundDelivery? Delivery = null,
        // Set when the sweep found a text the webhook missed: its give-up clock starts here,
        // not at ReceivedAt, so a text missed for hours isn't given up on as soon as it is found.
        DateTimeOffset? RecoveredAt = null
    );
}
