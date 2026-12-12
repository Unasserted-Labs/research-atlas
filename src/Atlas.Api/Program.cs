using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.KnowledgeGraph;
using Atlas.Api.Knowledge;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Atlas.Api.Organization;
using Atlas.Api.Backups;
using Atlas.Api.Hosting;
using Atlas.Api.Integrations;
using Atlas.Api.Mcp;
using Atlas.Api.Conversations;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Settings;
using Atlas.Api.Discovery;
using Atlas.Api.Specialists;
using Microsoft.EntityFrameworkCore;

if (args.Contains("--mcp", StringComparer.Ordinal))
{
    Environment.ExitCode = await AtlasMcpHost.RunAsync();
    return;
}
var launch = LocalLaunchOptions.Parse(args);
if (launch.ShowHelp) { Console.WriteLine(LocalAppHost.Help); return; }
var builder = WebApplication.CreateBuilder(launch.FrameworkArguments);
builder.ConfigureLocalHost(launch);
builder.AddServiceDefaults();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 96 * 1024 * 1024);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton<ResearchLimits>();
builder.Services.AddSingleton<WorkRuntime>();
builder.Services.AddSingleton<SpecialistLibrary>();
builder.Services.AddSingleton<SpecialistWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SpecialistWorker>());
builder.Services.AddScoped<AtlasApplication>();
builder.Services.AddScoped<ChatResearchApplication>();
builder.Services.AddScoped<ContextBuilder>();
builder.Services.AddScoped<BudgetService>();
builder.Services.AddScoped<ProposalService>();
builder.Services.AddScoped<WorkflowService>();
builder.Services.AddScoped<ImportApplication>();
builder.Services.AddWorkspaces();
builder.Services.AddOrganization(builder.Configuration);
builder.Services.AddBackups();
builder.Services.AddConversations();
builder.Services.AddLocalIntegrations();
builder.Services.AddResearchEngine(builder.Configuration);
builder.Services.AddSpecialists();
builder.Services.AddGlobalSettings();
builder.Services.AddOperatorSettingsActions();
builder.Services.AddScoped<DiscoveryApplication>();
builder.Services.AddDiscoveryActions();
builder.Services.AddAgentWorkflows();
builder.Services.AddKnowledgeSummaries(builder.Configuration);
builder.Services.AddScoped<KnowledgeReader>();
builder.Services.AddScoped<KnowledgeSessionFactory>();
builder.Services.AddCampaigns(builder.Configuration);
builder.Services.AddKnowledgeGraph(builder.Configuration);
builder.Services.AddDbContext<AtlasDb>(options =>
{
    var postgres = builder.Configuration.GetConnectionString("atlas");
    if (!string.IsNullOrWhiteSpace(postgres)) options.UseNpgsql(postgres, provider => provider.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    else
    {
        var configured = builder.Configuration["Data:SqlitePath"] ?? "data/atlas.db";
        var path = Path.GetFullPath(configured, builder.Environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        options.UseSqlite($"Data Source={path};Foreign Keys=True", provider => provider.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    }
});
if (!builder.Configuration.GetValue("Research:DisableWorker", false)) builder.Services.AddHostedService<ResearchWorker>();
if (!builder.Configuration.GetValue("Imports:DisableWorker", builder.Configuration.GetValue("Research:DisableWorker", false))) builder.Services.AddHostedService<ImportWorker>();

var app = builder.Build();
if (launch.DesktopHost)
{
    // Acquire the shared library lease before touching recovery records in an existing installation.
    _ = app.Services.GetRequiredService<SpecialistStore>();
    app.BindDesktopLifetime();
}
app.RejectAgentAuthorization();
app.Use(async (context, next) =>
{
    try
    {
        if (context.Request.Path.StartsWithSegments("/api") && context.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
        {
            var contentType = context.Request.ContentType?.Split(';')[0].Trim();
            if (!string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new AtlasProblem(415, "JSON required", "Send mutations with Content-Type: application/json.");
            var origin = context.Request.Headers.Origin.ToString();
            var self = $"{context.Request.Scheme}://{context.Request.Host}";
            var allowed = app.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [];
            if ((!string.IsNullOrEmpty(origin) && origin != self && !allowed.Contains(origin, StringComparer.OrdinalIgnoreCase)) || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                throw new AtlasProblem(403, "Origin rejected", "This local workspace only accepts changes from its configured UI origin.");
        }
        await next();
    }
    catch (AtlasProblem error)
    {
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: error.Status, title: error.Title, detail: error.Message).ExecuteAsync(context);
    }
    catch (BadHttpRequestException error)
    {
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: error.StatusCode, title: "Invalid request", detail: "The request body or parameters are invalid.").ExecuteAsync(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception error)
    {
        app.Logger.LogError("Request failed with {ExceptionType}. Details suppressed to keep provider credentials out of logs.", error.GetType().Name);
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: 500, title: "Request failed", detail: "The application could not complete this request. Check the server configuration and try again.").ExecuteAsync(context);
    }
});

app.MapDefaultEndpoints();
app.MapProviderEndpoints();
app.MapSpecialistEndpoints();
app.MapSpecialists();
app.MapGlobalSettingsEndpoints();
app.MapKnowledgeGraphEndpoints();
app.MapKnowledgeEndpoints();
app.MapKnowledgeSummaryEndpoints();
app.MapImportEndpoints();
app.MapWorkspaceEndpoints();
app.MapOrganizationEndpoints();
app.MapBackupEndpoints();
app.MapConversationEndpoints();
app.MapPost("/api/conversations/{conversationId}/messages/{messageId}/discoveries/{conceptId}/save", (string conversationId, string messageId, string conceptId, DiscoveryActionRequest request, DiscoveryApplication service, CancellationToken ct) => service.SaveAsync(conversationId, messageId, conceptId, request, ct));
app.MapPost("/api/conversations/{conversationId}/messages/{messageId}/discoveries/{conceptId}/investigate", (string conversationId, string messageId, string conceptId, DiscoveryActionRequest request, DiscoveryApplication service, CancellationToken ct) => service.InvestigateAsync(conversationId, messageId, conceptId, request, ct));
app.MapPost("/api/conversations/{conversationId}/messages/{messageId}/research-action", (string conversationId, string messageId, ChatActionRequest request, ChatResearchApplication application, CancellationToken ct) => application.ExecuteAsync(conversationId, messageId, request, ct));
app.MapIntegrationEndpoints();
app.MapCampaignEndpoints();
app.MapEmbeddedUi(launch);
app.MapGet("/api/state", (AtlasApplication application, CancellationToken ct) => application.StateAsync(ct));
app.MapPost("/api/setup", (SetupRequest request, AtlasApplication application, CancellationToken ct) => application.SetupAsync(request, ct));
app.MapPatch("/api/workspace", (WorkspaceRequest request, AtlasApplication application, CancellationToken ct) => application.UpdateWorkspaceAsync(request, ct));
app.MapPost("/api/nodes", (CreateNodeRequest request, AtlasApplication application, CancellationToken ct) => application.CreateNodeAsync(request, ct));
app.MapPatch("/api/nodes/{id}", (string id, UpdateNodeRequest request, AtlasApplication application, CancellationToken ct) => application.UpdateNodeAsync(id, request, ct));
app.MapGet("/api/nodes/{id}/messages", (string id, AtlasApplication application, CancellationToken ct) => application.MessagesAsync(id, ct));
app.MapPost("/api/nodes/{id}/messages", (string id, MessageRequest request, AtlasApplication application, CancellationToken ct) => application.ChatAsync(id, request, ct));
app.MapGet("/api/nodes/{id}/scope", (string id, bool? includeRelated, AtlasApplication application, CancellationToken ct) => application.ScopeAsync(id, ct, includeRelated ?? false));
app.MapPost("/api/nodes/{id}/research", (string id, StartResearchRequest? request, AtlasApplication application, CancellationToken ct) => application.StartResearchAsync(id, ct, request));
app.MapPost("/api/nodes/{id}/assess", (string id, AssessmentRequest request, AtlasApplication application, CancellationToken ct) => application.AssessAsync(id, request, ct));
app.MapGet("/api/nodes/{id}/activity", (string id, WorkflowService workflow, CancellationToken ct) => workflow.ActivityAsync(id, ct));
app.MapGet("/api/goals/{id}", (string id, WorkflowService workflow, CancellationToken ct) => workflow.GoalAsync(id, ct));
app.MapPost("/api/proposals/{id}/decision", (string id, DecisionRequest request, AtlasApplication application, CancellationToken ct) => application.DecideAsync(id, request, ct));
app.MapPost("/api/jobs/{id}/cancel", (string id, AtlasApplication application, CancellationToken ct) => application.CancelAsync(id, ct));
app.MapGet("/api/export", (BackupService application, CancellationToken ct) => application.ExportAsync(ct));

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
    await db.Database.EnsureCreatedAsync();
    await ImportSchemaUpgrade.ApplyAsync(db);
    await ContextSchemaUpgrade.ApplyColumnsAsync(db);
    await WorkspaceSchemaUpgrade.ApplyAsync(db);
    await KnowledgeSummarySchema.ApplyAsync(db);
    // A saved user message is not a promise to replay a paid call after a process crash.
    // Run this before accepting HTTP requests, while there can be no active conversations.
    await ConversationExecutionWorker.RecoverAsync(db);
    if (db.Database.IsSqlite()) await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
}
await app.RunAsync();

public partial class Program { }
