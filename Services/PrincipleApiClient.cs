using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SMS_Bridge.Models;
using SMS_Bridge.SmsProviders;

namespace SMS_Bridge.Services
{
    public class PrincipleApiClient
    {
        private readonly HttpClient _httpClient;
        private readonly PrincipleOptions _options;
        private readonly string _apiKey;

        public PrincipleApiClient(HttpClient httpClient, IConfiguration configuration, Configuration fileConfiguration)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _options = configuration.GetSection("Principle").Get<PrincipleOptions>()!;
            _options.ApiBaseUrl = _options.ApiBaseUrl.TrimEnd('/');
            _apiKey = fileConfiguration.GetSetting("Principle:API_KEY");

            if (_options.Enabled && string.IsNullOrWhiteSpace(_apiKey))
            {
                throw new InvalidOperationException("Principle.API_KEY must be configured when Principle integration is enabled.");
            }
            else
            {
                // Happy case handled below
            }
        }

        public bool Enabled => _options.Enabled;

        public IReadOnlyList<string> PracticeIds => _options.PracticeIds;

        public async Task<List<PrinciplePatient>> SearchPatientsByPhoneAsync(string practiceId, string phoneNumber)
        {
            var url = $"{_options.ApiBaseUrl}/v1/patients?practiceId={Uri.EscapeDataString(practiceId)}&phoneNumber={Uri.EscapeDataString(phoneNumber)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddHeaders(request);
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync(AppJsonSerializerContext.Default.PrinciplePatientSearchResponse);
            return result?.Data ?? new List<PrinciplePatient>();
        }

        public async Task CreateInboundSmsMessageAsync(string patientId, string body, string practiceId)
        {
            var url = $"{_options.ApiBaseUrl}/v1/patients/{Uri.EscapeDataString(patientId)}/sms-messages";
            var payload = new PrincipleSmsMessageCreate(
                Body: body,
                Direction: "inbound",
                Status: "sent",
                PracticeId: practiceId
            );
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(payload, AppJsonSerializerContext.Default.PrincipleSmsMessageCreate),
                    Encoding.UTF8,
                    "application/json")
            };
            AddHeaders(request);
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        // status is "sent", "delivered" or "failed" (updateSMSMessageStatus).
        public async Task UpdateSmsMessageStatusAsync(string patientId, string smsMessageId, string status)
        {
            var url = $"{_options.ApiBaseUrl}/v1/patients/{Uri.EscapeDataString(patientId)}/sms-messages/{Uri.EscapeDataString(smsMessageId)}/status";
            using var request = new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new PrincipleSmsMessageStatusUpdate(status), AppJsonSerializerContext.Default.PrincipleSmsMessageStatusUpdate),
                    Encoding.UTF8,
                    "application/json")
            };
            AddHeaders(request);
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        // Appointments whose time falls between from and to (listAppointmentsByDateRange).
        public Task<List<PrincipleAppointment>> ListAppointmentsAsync(string practiceId, DateTimeOffset from, DateTimeOffset to) =>
            ListAllAsync(
                $"{_options.ApiBaseUrl}/v1/appointments?practiceId={Uri.EscapeDataString(practiceId)}&from={Uri.EscapeDataString(from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"))}&to={Uri.EscapeDataString(to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"))}",
                AppJsonSerializerContext.Default.PrinciplePagePrincipleAppointment,
                appointment => appointment.Id);

        // The patient's outbound texts (listSMSMessages).
        public Task<List<PrincipleSmsMessage>> ListOutboundSmsMessagesAsync(string patientId) =>
            ListAllAsync(
                $"{_options.ApiBaseUrl}/v1/patients/{Uri.EscapeDataString(patientId)}/sms-messages?direction=outbound",
                AppJsonSerializerContext.Default.PrinciplePagePrincipleSmsMessage,
                message => message.Id);

        private const int PageSize = 100;
        private const int MaxPages = 1000;

        // Follows meta.nextOffsetId to the last page. Principle answers an offsetId it can't place
        // with the first page again, so a repeated row means the walk restarted, and is refused
        // rather than counted twice.
        private async Task<List<T>> ListAllAsync<T>(string url, JsonTypeInfo<PrinciplePage<T>> typeInfo, Func<T, string> id)
        {
            var rows = new List<T>();
            var seen = new HashSet<string>();
            string? offsetId = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var pageUrl = $"{url}&limit={PageSize}" + (offsetId == null ? "" : $"&offsetId={Uri.EscapeDataString(offsetId)}");
                using var request = new HttpRequestMessage(HttpMethod.Get, pageUrl);
                AddHeaders(request);
                using var response = await _httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync(typeInfo)
                    ?? throw new InvalidOperationException($"Principle returned an empty body for {pageUrl}");
                foreach (var row in result.Data)
                {
                    if (!seen.Add(id(row)))
                    {
                        throw new InvalidOperationException($"Principle repeated row {id(row)} while paging {url}");
                    }
                    else
                    {
                        rows.Add(row);
                    }
                }

                offsetId = result.Meta?.NextOffsetId;
                if (string.IsNullOrEmpty(offsetId))
                    return rows;
                else
                {
                    // More pages follow
                }
            }
            throw new InvalidOperationException($"Principle returned more than {MaxPages} pages for {url}");
        }

        private void AddHeaders(HttpRequestMessage request)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("X-API-Key", _apiKey);
        }
    }
}
