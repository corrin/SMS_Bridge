using Microsoft.Extensions.DependencyInjection;
using SMS_Bridge;
using SMS_Bridge.Models;
using Microsoft.Extensions.Configuration;
using SMS_Bridge.SmsProviders;
using SMS_Bridge.Services;
using System.Diagnostics;
using System.Text.Json;
using System.Net.Http.Headers;
using System.Text;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using Microsoft.AspNetCore.DataProtection;
using System.Net;
using System.Linq;
using System.Text.Json.Serialization;

// TODO: Enhancement.
// On QUIT: Log all received messages in the dictionary
// And reload that dictionary on dictionary on startup

// JustRemotePhone's SDK isn't shipped with the bridge (see the csproj); Call Centre installs it.
const string JustRemotePhoneSdk = @"C:\Program Files (x86)\JustPhone\CallCenter\SDK\bin";
System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    if (name.Name != "RemotePhoneService") return null;
    var path = Path.Combine(JustRemotePhoneSdk, "RemotePhoneService.dll");
    if (!File.Exists(path))
        throw new FileNotFoundException($"Install JustRemotePhone Call Centre: {path} is missing.");
    return context.LoadFromAssemblyPath(path);
};

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(opts =>
    opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase
);

Console.WriteLine("Starting SMS_Bridge application...");

// Build identity: InformationalVersion carries the git commit hash (see EmbedGitCommitHash in the csproj)
var versionAttribute = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
    System.Reflection.Assembly.GetExecutingAssembly(),
    typeof(System.Reflection.AssemblyInformationalVersionAttribute));
string buildVersion;
if (versionAttribute == null)
{
    buildVersion = "unknown";
}
else
{
    buildVersion = versionAttribute.InformationalVersion;
}
Console.WriteLine($"Build: {buildVersion}");

Console.WriteLine("About to start the main try/catch...");

// Define configuredProviderType at a higher scope so it's available in the catch block
SmsProviderType configuredProviderType = SmsProviderType.BuggyCodeNeedsFixing;

try
{
    Logger.Initialize();

    // Configuration setup and validation
    var configuration = builder.Configuration;
    configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
    configuration.AddJsonFile(Path.Combine(AppData.BasePath, "install-settings.json"), optional: false, reloadOnChange: true);

    ValidateConfigMerge();

    // Caddy runs on the same machine and proxies to localhost:5170, so the default listens on
    // loopback only; Kestrel binds "localhost" to both 127.0.0.1 and ::1. A proxy on another machine needs this set to the LAN address, with the
    // Windows firewall limiting the port to that proxy.
    builder.WebHost.UseUrls(configuration["Hosting:ListenUrl"]
        ?? throw new InvalidOperationException("Hosting:ListenUrl must be configured in appsettings.json"));

    var smsProvider = configuration["SmsSettings:Provider"]?.ToLower() ??
        throw new InvalidOperationException("SMS provider must be configured in appsettings.json");

    if (!Enum.TryParse(smsProvider, true, out configuredProviderType))
    {
        configuredProviderType = SmsProviderType.BuggyCodeNeedsFixing;
    }
    else
    {
        // Provider type parsed successfully
    }

    Configuration fileConfiguration = new Configuration(configuration);
    var apiKey = fileConfiguration.GetApiKey();

    var isDebugMode = configuration.GetValue<bool>("SmsSettings:EnableDebugMode");


    if (isDebugMode && string.IsNullOrEmpty(configuration["SmsSettings:TestingPhoneNumber"]))
    {
        Logger.LogWarning(
            provider: configuredProviderType,
            eventType: "Configuration",
            details: "Debug mode is enabled but no testing phone number is configured",
            SMSBridgeID: default
        );
    }
    else
    {
        // Debug mode not active or testing phone number is configured
    }

    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
    });

    builder.Services.AddSingleton(fileConfiguration);
    builder.Services.AddSingleton<BridgeHealth>();
    builder.Services.AddSingleton<PrincipleOutboundSmsStore>();
    builder.Services.AddSingleton<PrincipleApiClient>(services =>
    {
        var httpClient = new HttpClient();
        return new PrincipleApiClient(httpClient, configuration, fileConfiguration);
    });
    builder.Services.AddSingleton<PrincipleWebhookService>();
    builder.Services.AddSingleton<PrincipleInboundSmsWriter>();
    builder.Services.AddSingleton<SmsReceivedHandler>(services =>
        new SmsReceivedHandler(configuredProviderType, services.GetRequiredService<BridgeHealth>(), services.GetService<PrincipleInboundSmsWriter>()));

        // Initialize the appropriate SMS provider based on configuration
        builder.Services.AddSingleton<ISmsProvider>(services =>
        {
            var httpClient = new HttpClient();
            var principleInboundSmsWriter = services.GetService<PrincipleInboundSmsWriter>();
            var smsReceivedHandler = services.GetRequiredService<SmsReceivedHandler>();

            // We already parsed the provider type earlier, use it here
            ISmsProvider provider = configuredProviderType switch
            {
                SmsProviderType.JustRemotePhone => new JustRemotePhoneSmsProvider(smsReceivedHandler, services.GetRequiredService<TimeProvider>()),
                SmsProviderType.Diafaan => new DiafaanSmsProvider(httpClient, configuration, smsReceivedHandler),
                SmsProviderType.ETxt => CreateETxtProvider(configuration, fileConfiguration, httpClient, smsReceivedHandler),
                _ => throw new InvalidOperationException($"Unsupported SMS provider: {smsProvider}") // This case should not be reached if parsing is successful
            };


        Logger.LogInfo(
            provider: configuredProviderType,
            eventType: "Configuration",
            details: $"Initialized SMS provider: {smsProvider}",
            SMSBridgeID: default
        );

        return provider;
    });

    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<SmsQueueService>();
    builder.Services.AddSingleton<PrincipleMissedSmsSweep>();
    builder.Services.AddSingleton(services => CallCentreWatchdog.For(
        (JustRemotePhoneSmsProvider)services.GetRequiredService<ISmsProvider>(),
        services.GetRequiredService<SmsQueueService>(),
        services.GetRequiredService<TimeProvider>()));
    builder.Services.AddApiKeyAuthentication(apiKey, configuredProviderType);

    var app = builder.Build();

    app.Services.GetRequiredService<ISmsProvider>(); // Force instantiation at startup
    app.Services.GetRequiredService<SmsQueueService>(); // Resumes texts stored before a restart without waiting for a new one
    if (app.Services.GetRequiredService<PrincipleApiClient>().Enabled)
    {
        app.Services.GetRequiredService<PrincipleMissedSmsSweep>(); // Takes up texts Principle created while the bridge was down
    }
    else
    {
        // No Principle texts to miss
    }
    if (configuredProviderType == SmsProviderType.JustRemotePhone)
    {
        app.Services.GetRequiredService<CallCentreWatchdog>(); // Starts watching Call Centre's connections to the phone
    }
    else
    {
        // Other providers have no Call Centre to watch
    }

    var smsGatewayApi = app.MapGroup("/smsgateway");

    // Endpoint for sending SMS messages
    smsGatewayApi.MapPost("/send-sms", (SendSmsRequest request, SmsQueueService smsQueueService) =>
    {
        try
        {
            var destinationNumber = request.PhoneNumber;

            if (isDebugMode)
            {
                var allowedNumbers = configuration.GetSection("SmsSettings:AllowedTestNumbers")
                    .Get<string[]>()!;

                if (allowedNumbers.Select(n => n.TrimStart('+')).Contains(destinationNumber.TrimStart('+')))
                    goto skipDebugRedirect;
                else
                {
                    // Not an allowed test number, redirect
                }

                var testNumber = configuration["SmsSettings:TestingPhoneNumber"];
                if (!string.IsNullOrEmpty(testNumber))
                {
                    Logger.LogInfo(
                        provider: configuredProviderType,
                        eventType: "DebugRedirect",
                        details: $"Redirecting SMS from {destinationNumber} to {testNumber}"
                    );
                    destinationNumber = testNumber;
                }
                else
                {
                    // No test number configured
                }
                skipDebugRedirect:;
            }
            else
            {
                // Not in debug mode, no redirect
            }

            var modifiedRequest = request with { PhoneNumber = destinationNumber };

            var smsBridgeID = smsQueueService.QueueSms(modifiedRequest);
            return Results.Json(
                new Result(
                    Success: true,
                    Message: "SMS queued for sending",
                    SMSBridgeID: smsBridgeID.Value.ToString()
                ),
                AppJsonSerializerContext.Default.Result
            );
        }
        catch (Exception ex)
        {
            return Results.Problem("Failed to queue SMS for sending: " + ex.Message);
        }
    });

    // Note SMSBridgeID is the SMSBridgeID - it's the ID we use when talking to external systems (OD mostly)
    // and providerMessageID is the ID used internally by providers (e.g. eTXT, Diafaan, etc.)
    smsGatewayApi.MapGet("/sms-status/{smsBridgeId:guid}", 
    async (Guid smsBridgeId, ISmsProvider smsProvider) =>
    {
        if (smsProvider is not JustRemotePhoneSmsProvider provider)
            return Results.BadRequest("Unsupported SMS provider");
        else
        {
            // Happy case handled below
        }

        var status = await provider.GetMessageStatus(new SmsBridgeId(smsBridgeId));

        return Results.Json(
            new MessageStatusResponse(
                MessageID: smsBridgeId.ToString(),
                Status:    status
            ),
            AppJsonSerializerContext.Default.MessageStatusResponse
        );
    });

    smsGatewayApi.MapGet("/received-sms", async (ISmsProvider smsProvider) =>
    {
        try
        {
            if (smsProvider is not JustRemotePhoneSmsProvider provider)
                return Results.BadRequest("Unsupported SMS provider");
            else
            {
                // Happy case handled below
            }

            var messages = await provider.GetReceivedMessages();
            var flat = messages.Select(m => new {
                messageID         = m.MessageID.Value,
                providerMessageID = m.ProviderMessageID.Value,
                fromNumber        = m.FromNumber,
                messageText       = m.MessageText,
                receivedAt        = m.ReceivedAt
            });

            return Results.Json(flat);
        }
        catch (Exception ex)
        {
            Logger.LogError(
                provider: configuredProviderType,
                eventType: "GetReceivedMessagesEndpoint",
                details: $"Error in received-sms endpoint: {ex.Message}"
            );
            return Results.Problem(
                detail: "An error occurred while retrieving messages",
                statusCode: 500,
                title: "Internal Server Error"
            );
        }
    });

    smsGatewayApi.MapGet("/recent-status-values", async (ISmsProvider smsProvider) =>
    {
        SmsProviderType CurrentSMSProvider = smsProvider switch
        {
            JustRemotePhoneSmsProvider => SmsProviderType.JustRemotePhone,
            ETxtSmsProvider => SmsProviderType.ETxt,
            DiafaanSmsProvider => SmsProviderType.Diafaan,
            _ => SmsProviderType.BuggyCodeNeedsFixing // Fallback for unsupported providers
        };
        try
        {
            if (smsProvider is not JustRemotePhoneSmsProvider provider)
            {
                return Results.BadRequest("Unsupported SMS provider");
            }
            else
            {
                // Happy case handled below
            }

            var statuses = await provider.GetRecentMessageStatuses();
            return Results.Json(
                statuses,
                AppJsonSerializerContext.Default.IEnumerableMessageStatusRecord
            );

        }
        catch (Exception ex)
        {
            Logger.LogError(
                provider: CurrentSMSProvider,
                eventType: "GetReceivedMessagesEndpoint",
                details: $"Error in received-sms endpoint: {ex.Message}",
                SMSBridgeID: default
            );
            return Results.Problem(
                detail: "An error occurred while retrieving messages",
                statusCode: 500,
                title: "Internal Server Error"
            );
        }
    });

    smsGatewayApi.MapGet("/delete-received-sms/{messageId}", async (string messageId, ISmsProvider smsProvider) =>
    {
        if (!Guid.TryParse(messageId, out var smsBridgeIdGuid))
        {
            return Results.BadRequest("Invalid message ID format");
        }
        else
        {
            // Happy case handled below
        }
        var smsBridgeId = new SmsBridgeId(smsBridgeIdGuid);

        if (smsProvider is not JustRemotePhoneSmsProvider provider)
        {
            return Results.BadRequest("Unsupported SMS provider");
        }
        else
        {
            // Happy case handled below
        }

        // BUGGY.  Work out the call
        var result = await provider.DeleteReceivedMessage(smsBridgeId);
        if (result.Deleted)
        {
            return Results.Ok(result);
        }
        else
        {
            return Results.NotFound(result);
        }
    });

    smsGatewayApi.MapGet("/gateway-status", () =>
    {
        return Results.Ok($"Gateway is up and running. Build: {buildVersion}");
    });

    if (configuredProviderType == SmsProviderType.JustRemotePhone)
    {
        smsGatewayApi.MapGet("/phone-status", (ISmsProvider smsProvider, BridgeHealth health, SmsQueueService queue, CallCentreWatchdog watchdog) =>
            Results.Ok(watchdog.WithRestarts(queue.WithSends(health.WithPhone(((JustRemotePhoneSmsProvider)smsProvider).GetPhoneStatus())))));
    }
    else
    {
        // Other providers have no phone link to report
    }

    // Principle texts the bridge gave up on, until a later text to the same number goes out.
    // dental_practice_admin shows them to staff.
    smsGatewayApi.MapGet("/failed-sms", async (PrincipleOutboundSmsStore store) =>
        Results.Ok(new FailedSmsResponse(await store.FailedAsync())));

    smsGatewayApi.MapGet("/debug-status", () =>
    {
        var resp = new DebugStatusResponse(
            IsDebugMode: isDebugMode,
            TestingPhoneNumber: configuration["SmsSettings:TestingPhoneNumber"]!,
            AllowedTestNumbers: configuration.GetSection("SmsSettings:AllowedTestNumbers")
                .Get<string[]>()!
        );
        return Results.Ok(resp);
    });

    if (isDebugMode)
    {
        var testingApi = smsGatewayApi.MapGroup("/test");
        Testing.RegisterTestingEndpoints(testingApi, configuration);

        Logger.LogInfo(
            provider: configuredProviderType,
            eventType: "Configuration",
            details: "Debug mode enabled - test endpoints registered"
        );
    }

    // Webhooks authenticate per-provider (HMAC or callback key) instead of X-API-Key.
    var webhooksApi = app.MapGroup("/smsgateway/webhooks").AllowAnonymous();
    Webhooks.RegisterWebhookEndpoints(webhooksApi, builder.Configuration);

    webhooksApi.MapPost("/principle", async (HttpRequest request, PrincipleWebhookService principleWebhook) =>
    {
        return await principleWebhook.HandleAsync(request);
    });

    Logger.LogInfo(
        provider: configuredProviderType,
        eventType: "Configuration",
        details: $"SMS Gateway initialized in {(isDebugMode ? "debug" : "production")} mode, build {buildVersion}"
    );

    app.Run();
}
catch (Exception ex)
{
    Console.WriteLine($"Application failed to start. About to log: {ex}");

    Logger.LogCritical(
        provider: configuredProviderType,
        eventType: "StartupFailure",
        details: $"Application failed to start: {ex.Message}"
    );
    throw;
}


// Validate that every key in install-settings.json exists in appsettings.json
static void ValidateConfigMerge()
{
    var appsettingsPath = "appsettings.json";
    var installPath = Path.Combine(AppData.BasePath, "install-settings.json");

    var jsonOptions = new JsonDocumentOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    using var appsettingsDoc = JsonDocument.Parse(File.ReadAllText(appsettingsPath), jsonOptions);
    using var installDoc = JsonDocument.Parse(File.ReadAllText(installPath), jsonOptions);

    var missingKeys = new List<string>();
    FindMissingKeys(appsettingsDoc.RootElement, installDoc.RootElement, "", missingKeys);

    if (missingKeys.Count > 0)
    {
        throw new InvalidOperationException(
            "install-settings.json contains keys not declared in appsettings.json: " +
            string.Join(", ", missingKeys));
    }
    else
    {
        // Happy case handled below
    }
}

static void FindMissingKeys(JsonElement appsettings, JsonElement install, string path, List<string> missingKeys)
{
    foreach (var property in install.EnumerateObject())
    {
        var currentPath = string.IsNullOrEmpty(path) ? property.Name : $"{path}:{property.Name}";

        if (!appsettings.TryGetProperty(property.Name, out var appProperty))
        {
            missingKeys.Add(currentPath);
        }
        else if (property.Value.ValueKind == JsonValueKind.Object &&
                 appProperty.ValueKind == JsonValueKind.Object)
        {
            FindMissingKeys(appProperty, property.Value, currentPath, missingKeys);
        }
    }
}

// Factory method to create ETxtSmsProvider with required dependencies
static ETxtSmsProvider CreateETxtProvider(IConfiguration configuration, Configuration fileConfiguration, HttpClient httpClient, SmsReceivedHandler smsReceivedHandler)
{
    var apiKey = fileConfiguration.GetRequiredProviderSetting("etxt", "API_KEY");
    var apiSecret = fileConfiguration.GetRequiredProviderSetting("etxt", "API_SECRET");
    return new ETxtSmsProvider(httpClient, apiKey, apiSecret, configuration, fileConfiguration, smsReceivedHandler);
}
