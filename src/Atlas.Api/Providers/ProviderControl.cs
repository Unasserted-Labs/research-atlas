using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Providers;

/// <summary>Shared operational controls for the owner UI and explicitly delegated
/// Atlas operators. Credentials and browser sign-in remain outside this surface.</summary>
public sealed class ProviderControl(ProviderSettings settings, IResearchEngine engine, ChatGptAuthService auth,
    WorkRuntime runtime, ResearchLimits limits, AtlasDb db)
{
    public object Status() => new { Provider = engine.Info, Connection = auth.Status };
    public async Task<object> ModelsAsync(CancellationToken ct) => new { Models = await auth.ListModelsAsync(ct) };
    public async Task<object> DisconnectAsync(CancellationToken ct) => new { Connected = false, Detail = await auth.SignOutAsync(ct) };

    public async Task<EngineInfo> ConfigureAsync(ProviderConfigurationRequest request, CancellationToken ct)
    {
        var mode = request.Mode?.Trim().ToLowerInvariant() ?? "";
        if (mode == "chatgpt" && auth.Status.PlanEnabled)
        {
            var model = string.IsNullOrWhiteSpace(request.Model) ? settings.Current.Model : request.Model.Trim();
            var available = await auth.ListModelsAsync(ct);
            if (!available.Any(x => x.Id == model))
                throw new ProviderException("Choose a model from the connected ChatGPT account's current model list.", 400);
        }
        await runtime.Writes.WaitAsync(ct);
        var slots = 0;
        try
        {
            if (await db.Set<Atlas.Api.Conversations.ConversationExecution>().AnyAsync(e => e.Status == "queued" || e.Status == "running", ct))
                throw new ProviderException("Finish or stop active conversation responses before changing provider settings.", 409);
            if (await db.Set<ResearchCampaign>().AnyAsync(c => c.Status == "queued" || c.Status == "running", ct))
                throw new ProviderException("Pause or finish active research campaigns before changing provider settings.", 409);
            if (await db.Jobs.AnyAsync(x => x.Status == "queued" || x.Status == "running", ct))
                throw new ProviderException("Finish or cancel queued and running research before changing provider settings.", 409);
            if (await db.Imports.AnyAsync(x => x.Status == "queued" || x.Status == "analyzing", ct))
                throw new ProviderException("Finish or cancel queued and analyzing imports before changing provider settings.", 409);
            if (await db.OrganizationPreviews.AnyAsync(x => x.Status == "queued" || x.Status == "analyzing", ct))
                throw new ProviderException("Finish or cancel organization previews before changing provider settings.", 409);
            for (; slots < limits.Concurrency; slots++)
                if (!runtime.Executions.Wait(0))
                    throw new ProviderException("Wait for the current chat or research response before changing provider settings.", 409);
            settings.Update(mode, request.Model);
            return engine.Info;
        }
        finally
        {
            if (slots > 0) runtime.Executions.Release(slots);
            runtime.Writes.Release();
        }
    }
}
