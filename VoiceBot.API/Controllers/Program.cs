using System.Reflection;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Options;
using VoiceBot.Application.Services;
using VoiceBot.API.Services;
using VoiceBot.Infrastructure.Backends;
using VoiceBot.Infrastructure.ExternalApis;
using VoiceBot.Infrastructure.Services;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// -----------------------------------------------------------------------
// ✅ LOGGING CONFIGURATION
// -----------------------------------------------------------------------
builder.Logging.ClearProviders();
builder.Logging.AddConsole();

var logger = LoggerFactory
    .Create(logging => logging.AddConsole())
    .CreateLogger("Program");

logger.LogInformation("🚀 Starting VoiceBot API...");

// -----------------------------------------------------------------------
// Controllers & API explorer
// -----------------------------------------------------------------------
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
    }
});

logger.LogInformation("✅ Controllers and Swagger configured");

// -----------------------------------------------------------------------
// HttpClient Configuration
// -----------------------------------------------------------------------
builder.Services.AddHttpClient("PythonPipeline", client =>
{
    var baseUrl = builder.Configuration["PythonPipeline:BaseUrl"]
        ?? throw new InvalidOperationException("Missing config key: PythonPipeline:BaseUrl");

    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromMinutes(5);

    logger.LogInformation("🌐 PythonPipeline HttpClient configured with BaseUrl: {BaseUrl}", baseUrl);
});

builder.Services.AddHttpClient("MetaGraphApi", client =>
{
    var baseUrl = builder.Configuration["Meta:Api:BaseUrl"] ?? "https://graph.facebook.com";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});

// -----------------------------------------------------------------------
// Pipeline Mode Selection
// -----------------------------------------------------------------------
var pipelineMode = builder.Configuration["PipelineMode"] ?? "Fast";

logger.LogInformation("⚙️ Selected Pipeline Mode: {PipelineMode}", pipelineMode);

switch (pipelineMode)
{
    case "Fast":
        builder.Services.AddScoped<ILlmBackend>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var http = factory.CreateClient("PythonPipeline");
            var backendLogger = sp.GetRequiredService<ILogger<FastPipelineBackend>>();

            backendLogger.LogInformation("🧠 FastPipelineBackend initialized");

            return new FastPipelineBackend(http, backendLogger);
        });
        break;

    case "WhatsAppTeam":
        builder.Services.AddScoped<ILlmBackend, WhatsAppTeamBackend>();
        logger.LogWarning("⚠️ Using WhatsAppTeamBackend (may be incomplete)");
        break;

    default:
        logger.LogError("❌ Invalid PipelineMode: {PipelineMode}", pipelineMode);
        throw new InvalidOperationException(
            $"Unknown PipelineMode '{pipelineMode}'. Valid values: \"Fast\", \"WhatsAppTeam\".");
}

// -----------------------------------------------------------------------
// Orchestrator
// -----------------------------------------------------------------------
builder.Services.AddScoped<IVoiceOrchestrator, VoiceOrchestrator>();
logger.LogInformation("🎯 VoiceOrchestrator registered");

builder.Services.Configure<MetaApiOptions>(builder.Configuration.GetSection("Meta:Api"));
builder.Services.Configure<MetaWebhookOptions>(builder.Configuration.GetSection("Meta:Webhook"));
builder.Services.Configure<WebRtcOptions>(builder.Configuration.GetSection("WebRtc"));


builder.Services.AddSingleton<FillerAudioCacheService>();
builder.Services.AddHostedService<FillerAudioCacheService>(provider => provider.GetRequiredService<FillerAudioCacheService>());

// Redis for filler language lookup (STT writes voice:{sessionId}:language)
try
{
    var redisConnectionString = builder.Configuration["VoiceBot:RedisConnectionString"] ?? "localhost:6379";
    var redisMultiplexer = ConnectionMultiplexer.Connect(redisConnectionString);
    builder.Services.AddSingleton<IConnectionMultiplexer>(redisMultiplexer);
    logger.LogInformation("✅ Redis connected for filler language lookup: {Redis}", redisConnectionString);
}
catch (Exception ex)
{
    logger.LogWarning("⚠️ Redis connection failed (filler will default to English): {Error}", ex.Message);
    // WebRtcHandler constructor accepts IConnectionMultiplexer? = null, so this is safe
}

builder.Services.AddSingleton<ISessionManager, SessionManager>();
builder.Services.AddSingleton<IMetaApiService, MetaApiService>();
builder.Services.AddSingleton<IWebRtcHandler, WebRtcHandler>();
builder.Services.AddHostedService<SessionCleanupService>();

// -----------------------------------------------------------------------
// CORS
// -----------------------------------------------------------------------
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins("https://initiated-mission-architect-beats.trycloudflare.com")
              .AllowAnyHeader()
              .AllowAnyOrigin()
              .AllowAnyMethod();
    });
});

logger.LogInformation("🌍 CORS policy configured");

// -----------------------------------------------------------------------
// Build App
// -----------------------------------------------------------------------
var app = builder.Build();

logger.LogInformation("🏗️ Application built successfully");

// -----------------------------------------------------------------------
// WebRTC Configuration Validation (Bug 3 fix)
// -----------------------------------------------------------------------
var webRtcOptions = builder.Configuration.GetSection("WebRtc").Get<WebRtcOptions>();
if (webRtcOptions != null)
{
    var turnServerCount = webRtcOptions.TurnServers?.Count ?? 0;
    if (turnServerCount == 0)
    {
        logger.LogWarning(
            "⚠️  [CRITICAL] No TURN servers configured in WebRtc:TurnServers. " +
            "Calls will FAIL if Meta's edge nodes cannot reach your server's public IP directly. " +
            "Configure at least one TURN server for production reliability. " +
            "See appsettings.json for the template.");
    }
    else
    {
        logger.LogInformation("✅ TURN servers configured: {TurnServerCount}", turnServerCount);
    }

    var stunServerCount = webRtcOptions.StunServers?.Count ?? 0;
    logger.LogInformation("✅ STUN servers configured: {StunServerCount}", stunServerCount);
}

// -----------------------------------------------------------------------
// Middleware pipeline
// -----------------------------------------------------------------------
app.UseCors("AllowFrontend");

app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

logger.LogInformation("🚦 Middleware pipeline configured");

// -----------------------------------------------------------------------
// Run App
// -----------------------------------------------------------------------
logger.LogInformation("🔥 VoiceBot API is running...");
app.Run();

public partial class Program { }