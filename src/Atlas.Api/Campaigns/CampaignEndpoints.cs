using Atlas.Api.Research;

namespace Atlas.Api.Campaigns;

public static class CampaignEndpoints
{
    public static IServiceCollection AddCampaigns(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<CampaignRuntime>(); services.AddSingleton<CampaignLimits>(); services.AddScoped<CampaignApplication>();
        services.AddSingleton<ICampaignReasoner>(provider => provider.GetRequiredService<IResearchEngine>() as ICampaignReasoner
            ?? throw new InvalidOperationException("The configured research engine must support campaign review."));
        if (!configuration.GetValue("Campaigns:DisableWorker", configuration.GetValue("Research:DisableWorker", false))) services.AddHostedService<CampaignWorker>();
        return services;
    }
    public static IEndpointRouteBuilder MapCampaignEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/campaigns", (string? conversationId, CampaignApplication application, CancellationToken ct) => application.ListAsync(conversationId, ct));
        routes.MapPost("/api/campaigns", (CreateCampaignRequest request, CampaignApplication application, CancellationToken ct) => application.CreateAsync(request, ct));
        routes.MapGet("/api/campaigns/{id}", (string id, CampaignApplication application, CancellationToken ct) => application.DetailAsync(id, ct));
        routes.MapGet("/api/campaigns/scopes/{scopeId}", (string scopeId, CampaignApplication application, CancellationToken ct) => application.DetailForScopeAsync(scopeId, ct));
        routes.MapPost("/api/campaigns/{id}/conversations", (string id, LinkCampaignConversation request, CampaignApplication application, CancellationToken ct) => application.LinkConversationAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/control", (string id, CampaignControlRequest request, CampaignApplication application, CancellationToken ct) => application.ControlAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/retry", (string id, CampaignRetryRequest request, CampaignApplication application, CancellationToken ct) => application.RetryAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/retry/stop", (string id, CampaignRetryStopRequest request, CampaignApplication application, CancellationToken ct) => application.StopRetryAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/milestones", (string id, SetCampaignMilestoneRequest request, CampaignApplication application, CancellationToken ct) => application.SetMilestoneAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/budget", (string id, CampaignBudgetChange request, CampaignApplication application, CancellationToken ct) => application.BudgetAsync(id, request, ct));
        routes.MapPost("/api/campaigns/{id}/scopes/{scopeId}/decision", (string id, string scopeId, CampaignScopeDecision request, CampaignApplication application, CancellationToken ct) => application.DecideAsync(id, scopeId, request, ct));
        routes.MapPost("/api/campaigns/{id}/scopes/{scopeId}/discussion", (string id, string scopeId, CampaignApplication application, CancellationToken ct) => application.DiscussAsync(id, scopeId, ct));
        return routes;
    }
}
