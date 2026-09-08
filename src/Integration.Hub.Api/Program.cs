using System.Text.Json;
using System.Text.Json.Serialization;
using Integration.Hub.Api.Application;
using Integration.Hub.Api.Endpoints;
using Integration.Hub.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Payroll.Platform;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// --- Logging ---------------------------------------------------------------
builder.Host.UseSerilog((context, config) => config
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("service", ServiceInfo.Name)
    .WriteTo.Console(new CompactJsonFormatter()));

// --- Configuration ---------------------------------------------------------
builder.Services.Configure<ConnectorOptions>(
    builder.Configuration.GetSection(ConnectorOptions.SectionName));

var connectorOptions =
    builder.Configuration.GetSection(ConnectorOptions.SectionName).Get<ConnectorOptions>()
    ?? new ConnectorOptions();

// --- Persistence -----------------------------------------------------------
var connectionString = PostgresConnectionString.Resolve(builder.Configuration);
builder.Services.AddDbContext<IntegrationDbContext>(options => options
    .UseNpgsql(connectionString)
    .UseSnakeCaseNamingConvention());

// --- Auth ------------------------------------------------------------------
builder.Services.AddPlatformAuth(
    builder.Configuration,
    [IntegrationEndpoints.ReadPolicy, IntegrationEndpoints.ManagePolicy]);

// --- Connectors ------------------------------------------------------------
builder.Services.AddSingleton<ISecretResolver, ConfigurationSecretResolver>();
builder.Services.AddSingleton<SimulatedOutboundConnector>();
builder.Services.AddHttpClient<RestOutboundConnector>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(connectorOptions.TimeoutSeconds);
});
builder.Services.AddSingleton<IConnectorFactory, ConnectorFactory>();

// --- Application services --------------------------------------------------
builder.Services.AddSingleton(new IdempotencyStore(IntegrationDbContext.Schema));
builder.Services.AddScoped<IntegrationService>();
builder.Services.AddHostedService<DeliveryDispatcher>();

// --- API -------------------------------------------------------------------
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

// The document's identity and the Swagger UI that renders it. See
// Platform/PlatformOpenApi.cs - the generator stays Microsoft.AspNetCore.OpenApi.
var apiInfo = new PlatformOpenApiInfo
{
    Title = "Integration Hub",
    Version = ServiceInfo.Version,
    Description =
        """
        Outbound and inbound integration between the PayrollFuturistic platform
        and external HRMS and accounting systems: connection registration,
        event enqueueing, and the delivery attempts made against each.

        **Authentication.** This service issues no tokens of its own. Present the
        access token from the payroll API's `POST /api/v1/auth/login`; it is
        validated here with the same shared secret.

        **Tenancy.** The tenant is taken from the token's `tenant_id` claim,
        overridable with an `X-Tenant-ID` header, and enforced by Postgres
        row-level security.

        **Idempotency.** Send an `Idempotency-Key` header on the create
        operations. The same key with the same body replays the original
        response; the same key with a different body is rejected with 409, so a
        retried request cannot enqueue the same event twice.

        **Credentials.** Connections store a credential *reference* only. The
        secret itself is resolved at delivery time and is never accepted or
        returned by this API.
        """,
    TagDescriptions = new Dictionary<string, string>
    {
        ["integrations"] = "Connections, events and delivery attempts.",
        ["system"] = "Liveness, readiness and service posture. No authentication required.",
    },
};

builder.Services.AddPlatformOpenApi(apiInfo);

var app = builder.Build();

// --- Pipeline --------------------------------------------------------------
app.UsePlatformPipeline(app.Environment);
app.UseAuthentication();
app.UseTenantContext();
app.UseAuthorization();

// Engage row-level security for the resolved tenant on this request's connection.
app.Use(async (ctx, next) =>
{
    var tenant = ctx.RequestServices.GetRequiredService<TenantContext>();
    if (tenant.IsResolved)
    {
        var db = ctx.RequestServices.GetRequiredService<IntegrationDbContext>();
        await TenantSession.ApplyAsync(db, tenant.TenantId, ct: ctx.RequestAborted);
        try
        {
            await next();
        }
        finally
        {
            await TenantSession.ClearAsync(db, ctx.RequestAborted);
        }

        return;
    }

    await next();
});

app.UsePlatformOpenApi(apiInfo);
app.MapSystemEndpoints();
app.MapIntegrationEndpoints();

app.MapGet("/", () => Results.Ok(new
{
    name = ServiceInfo.Name,
    version = ServiceInfo.Version,
    openapi = PlatformOpenApi.DocumentPath,
    docs = PlatformOpenApi.UiPath,
    health = "/api/v1/health",
})).AllowAnonymous().ExcludeFromDescription();

// --- Schema ----------------------------------------------------------------
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IntegrationDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var migrationsPath = Path.Combine(AppContext.BaseDirectory, "migrations");
    await SqlMigrator.ApplyAsync(db, migrationsPath, IntegrationDbContext.Schema, logger);
}

await app.RunAsync();

/// <summary>
/// Accepts either a native Npgsql connection string or the SQLAlchemy-style URL
/// the rest of the platform uses in .env, so one DATABASE_URL can be shared.
/// </summary>
internal static class PostgresConnectionString
{
    public static string Resolve(IConfiguration configuration)
    {
        var raw = configuration.GetConnectionString("Postgres")
                  ?? configuration["DATABASE_URL"]
                  ?? throw new InvalidOperationException(
                      "No database connection configured. Set ConnectionStrings:Postgres or DATABASE_URL.");

        return FromUrl(raw);
    }

    public static string FromUrl(string raw)
    {
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            return raw; // already a key/value Npgsql connection string
        }

        var normalised = raw
            .Replace("postgresql+asyncpg://", "postgresql://", StringComparison.OrdinalIgnoreCase)
            .Replace("postgresql+psycopg2://", "postgresql://", StringComparison.OrdinalIgnoreCase)
            .Replace("postgres://", "postgresql://", StringComparison.OrdinalIgnoreCase);

        var uri = new Uri(normalised);
        var parts = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(parts[0]);
        var password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        var database = uri.AbsolutePath.Trim('/');
        var port = uri.Port > 0 ? uri.Port : 5432;

        return $"Host={uri.Host};Port={port};Database={database};Username={user};Password={password}";
    }
}

/// <summary>Exposed so the test project can drive the same host.</summary>
public partial class Program;
