using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Endpoints;
using Momos.Host.Knowledge;
using Momos.Host.Reporting;
using Momos.Host.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
// Named enum values (not the underlying int) in request/response bodies — the
// OpenAPI metadata (.Produces<T>()) already promises a discoverable contract,
// and an integer alone doesn't tell a caller what it means. Momos.Worker's
// HostApiClient carries the matching converter on its own JsonSerializerOptions
// (separate deployable with no shared serialization config between the two).
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    RequiredBodyFields.Hold(options.SerializerOptions);
});
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<UnreadableRequestHandler>();
builder.Services.AddDbContext<MomosDbContext>(options =>
    options.UseNpgsql(ConnectionPoolDefaults.WithMaximumPoolSize(
        builder.Configuration.GetConnectionString("MomosDb")
            ?? throw new InvalidOperationException("ConnectionStrings:MomosDb is required."))));
builder.Services
    .AddOptions<InspectionClaimOptions>()
    .Bind(builder.Configuration.GetSection(InspectionClaimOptions.SectionName));
builder.Services
    .AddOptions<WorkerAuthOptions>()
    .Bind(builder.Configuration.GetSection(WorkerAuthOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<WorkerAuthOptions>, WorkerAuthOptionsValidator>();
builder.Services
    .AddOptions<OperatorAuthOptions>()
    .Bind(builder.Configuration.GetSection(OperatorAuthOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate<IOptions<WorkerAuthOptions>>(
        (auth, worker) => !worker.Value.Keys.ContainsValue(auth.ApiKey),
        $"{OperatorAuthOptions.SectionName}:ApiKey must differ from every key in {WorkerAuthOptions.SectionName}:Keys — a Worker's key would otherwise carry the operator's access.")
    .ValidateOnStart();
builder.Services.AddHostAccess();
builder.Services
    .AddOptions<WorkerCompatibilityOptions>()
    .Bind(builder.Configuration.GetSection(WorkerCompatibilityOptions.SectionName));
builder.Services
    .AddOptions<KnowledgeOptions>()
    .Bind(builder.Configuration.GetSection(KnowledgeOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services
    .AddOptions<ReportingOptions>()
    .Bind(builder.Configuration.GetSection(ReportingOptions.SectionName))
    .Validate(ReportingOptions.IsValid, $"{ReportingOptions.SectionName}:DefaultLanguage must be one of: {string.Join(", ", ReportLanguage.Supported)}.")
    .ValidateOnStart();
builder.Services.AddKnowledgeIndex();
builder.Services.AddSingleton<ModelKnowledgeProjector>();
builder.Services.AddSingleton<ModelProjectionSignal>();
builder.Services.AddHostedService<ModelProjectionService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    // A reverse proxy's own IP isn't known in advance in a platform-managed
    // deployment, so the default known-networks/known-proxies allowlist
    // (loopback only) would reject every real forwarded header — clear it
    // to trust the immediate upstream unconditionally.
    KnownIPNetworks = { },
    KnownProxies = { },
});
app.UseExceptionHandler();
app.UseHttpsRedirection();
// Refusals carry no body of their own; this gives them the problem document every other error has.
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapIntegrationClientEndpoints();
app.MapProjectEndpoints();
app.MapWorkerEndpoints();
app.MapInspectionRequestEndpoints();
app.MapInspectionReportEndpoints();
app.MapKnowledgeEndpoints();
app.MapAnalysisRequestEndpoints();
app.MapCheckupEndpoints();
app.MapExamRequestEndpoints();
app.MapProjectModelEndpoints();

app.Run();

public partial class Program;
