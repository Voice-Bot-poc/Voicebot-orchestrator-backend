using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Services;
using VoiceBot.Infrastructure.Backends;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();

var logger = LoggerFactory
    .Create(logging => logging.AddConsole())
    .CreateLogger("Program");

logger.LogInformation("Starting VoiceBot API...");

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

logger.LogInformation("Controllers and Swagger configured");

var pipelineMode = builder.Configuration["PipelineMode"] ?? "Fast";

logger.LogInformation("Selected Pipeline Mode: {PipelineMode}", pipelineMode);

switch (pipelineMode)
{
    case "Fast":
        builder.Services.AddScoped<ILlmBackend>(sp =>
        {
            var baseUrl = builder.Configuration["PythonPipeline:BaseUrl"]
                ?? throw new InvalidOperationException("Missing config key: PythonPipeline:BaseUrl");
            var backendLogger = sp.GetRequiredService<ILogger<FastPipelineBackend>>();

            backendLogger.LogInformation("FastPipelineBackend initialized");

            return new FastPipelineBackend(baseUrl, backendLogger);
        });
        break;

    case "WhatsAppTeam":
        builder.Services.AddScoped<ILlmBackend, WhatsAppTeamBackend>();
        logger.LogWarning("Using WhatsAppTeamBackend (may be incomplete)");
        break;

    default:
        logger.LogError("Invalid PipelineMode: {PipelineMode}", pipelineMode);
        throw new InvalidOperationException(
            $"Unknown PipelineMode '{pipelineMode}'. Valid values: \"Fast\", \"WhatsAppTeam\".");
}

builder.Services.AddScoped<IVoiceOrchestrator, VoiceOrchestrator>();
logger.LogInformation("VoiceOrchestrator registered");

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

logger.LogInformation("CORS policy configured");

var app = builder.Build();

logger.LogInformation("Application built successfully");

app.UseCors("AllowFrontend");

app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

logger.LogInformation("Middleware pipeline configured");
logger.LogInformation("VoiceBot API is running...");

app.Run();
