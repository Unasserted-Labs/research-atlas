using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Atlas.Api.Data;
using Atlas.Api.Conversations;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public sealed class AgentActionRuntime
{
    public System.Collections.Concurrent.ConcurrentDictionary<string, byte> Running { get; } = new();
}

public sealed class AgentActionApplication(AtlasDb db, WorkRuntime runtime, AgentActionRuntime actions,
    WorkspaceScope workspace, IServiceProvider services)
{
    private const int InlineCharacters = 64000;
    public const int MaxRequestBytes = 96 * 1024 * 1024;
    private const int MaxArgumentCharacters = MaxRequestBytes;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 64
    };
    private IReadOnlyList<AtlasActionDefinition> Definitions => AgentActionCatalog.BuiltIns
        .Concat(services.GetServices<AtlasActionDefinition>()).ToArray();

    public async Task<object> ConnectionAsync(IntegrationGrant grant, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var current = await RequireCurrentGrantAsync(grant, ct);
            var fullControl = GrantTokens.HasFullControl(current);
            var target = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Id == current.WorkspaceId, ct);
            var topic = await db.Nodes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == current.ScopeNodeId && n.WorkspaceId == current.WorkspaceId, ct);
            var provider = fullControl ? services.GetRequiredService<IResearchEngine>().Info : null;
            return new
            {
                current.Name, current.ScopeNodeId, current.Capabilities,
                Scope = fullControl ? "installation" : "scoped", DefaultWorkspaceId = current.WorkspaceId,
                DefaultLocation = new { current.WorkspaceId, WorkspaceName = target?.Name, current.ScopeNodeId, TopicTitle = topic?.Title,
                    Available = target is { ArchivedAt: null } && topic is { ArchivedAt: null } },
                InstanceVersion = Atlas.Api.Hosting.AtlasBuild.Version, AgentProtocol = Atlas.Api.Hosting.AtlasBuild.AgentProtocol,
                Provider = provider is null ? null : new { provider.Mode, provider.Model, provider.Configured },
                WorkspaceRouting = fullControl ? AgentWorkspaceResolver.Notice : "This connection is restricted to its workspace and topic subtree. It cannot run full-control workflow or operator actions.",
                Notice = "This is the live Atlas instance reached by this connection. Credentials and grant administration remain owner-only. The model selected for a campaign's next explicit continuation can differ from models recorded on its earlier invocations."
            };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> ListAsync(IntegrationGrant grant, CancellationToken ct, string? action = null, string? category = null)
    {
        var current = await RequireCurrentGrantAsync(grant, ct);
        var controlEnabled = current.Capabilities.Contains("controlAtlas", StringComparer.Ordinal);
        var all = Definitions;
        if (!string.IsNullOrWhiteSpace(action))
            all = [all.SingleOrDefault(a => a.Name == action) ?? throw AtlasProblem.NotFound("Atlas action")];
        else if (!string.IsNullOrWhiteSpace(category))
            all = all.Where(a => a.Name.StartsWith(category.Trim().TrimEnd('.') + ".", StringComparison.Ordinal)).ToArray();
        return new { Permission = "controlAtlas", ControlEnabled = controlEnabled,
            Scope = controlEnabled ? "installation" : "scoped", DefaultWorkspaceId = current.WorkspaceId,
            DefaultScopeNodeId = current.ScopeNodeId, WorkspaceRouting = AgentWorkspaceResolver.Notice,
            InstanceVersion = Atlas.Api.Hosting.AtlasBuild.Version,
            Actions = all.Select(a => !string.IsNullOrWhiteSpace(action)
                ? (object)new AgentActionDescriptor(a.Name, a.Description, JsonSerializer.SerializeToElement(Json.GetJsonSchemaAsNode(a.InputType), Json), a.Mutates, a.SpendsModelCalls)
                : new { a.Name, a.Description, a.Mutates, a.SpendsModelCalls }),
            Notice = (controlEnabled ? "Owner-delegated full Atlas control is enabled. " : "The owner must enable Full Atlas control in Settings → Connections before performing these actions. ") +
                "Actions may read private conversations, change research and settings, approve areas, accept measurements and resume work across workspaces. Credentials and grant administration are not delegated. Query an exact action name for its input schema; mutations require a stable idempotencyKey. Agent-reported evidence remains unverified." };
    }

    public async Task<AgentActionView> ExecuteAsync(IntegrationGrant grant, AgentActionRequest request, CancellationToken ct)
    {
        var name = InputRules.Text(request.Action, "Atlas action", 100);
        var definition = Definitions.SingleOrDefault(a => a.Name == name) ?? throw AtlasProblem.Invalid("Unknown Atlas action. Read list_atlas_actions for the supported catalog.");
        if (request.ArgumentsJson is null || request.ArgumentsJson.Length > MaxArgumentCharacters)
            throw AtlasProblem.Invalid("Action arguments must be a JSON object within the 96 MiB request limit; individual actions retain their own content limits.");
        JsonElement arguments;
        try
        {
            using var document = JsonDocument.Parse(request.ArgumentsJson, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw AtlasProblem.Invalid("Action arguments must be a JSON object.");
            ValidatePropertyNames(document.RootElement);
            arguments = document.RootElement.Clone();
            _ = arguments.Deserialize(definition.InputType, Json) ?? throw AtlasProblem.Invalid("Action arguments are required.");
        }
        catch (JsonException) { throw AtlasProblem.Invalid("Action arguments do not match the catalog schema. Unknown or invalid fields are rejected."); }
        var explicitWorkspace = AgentWorkspaceResolver.Normalize(request.WorkspaceId);
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : InputRules.Text(request.IdempotencyKey, "Idempotency key", 160);
        if (definition.Mutates && key is null) throw AtlasProblem.Invalid("Mutating Atlas actions require an idempotencyKey. Reuse it only for an exact retry.");
        var canonical = Canonical(arguments).ToJsonString(Json);
        AgentActionReceipt receipt;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var actor = await RequireControlAsync(grant, ct);
            if (key is not null && await db.Set<AgentActionReceipt>().SingleOrDefaultAsync(r => r.GrantId == grant.Id && r.IdempotencyKey == key, ct) is { } previous)
            {
                // A completed/uncertain action keeps its original target even if a
                // workspace is archived or the connection's legacy default changes.
                // Never resolve an exact retry again or replay its side effects.
                if (previous.RequestHash != RequestHash(name, explicitWorkspace ?? previous.WorkspaceId, canonical))
                    throw AtlasProblem.Conflict("This action key already identifies different arguments or a different workspace.");
                await RecoverInterruptedAsync(previous, ct);
                return View(previous, true);
            }
            var selectedWorkspace = await AgentWorkspaceResolver.ResolveAsync(db, actor, name, arguments, explicitWorkspace, ct);
            var hash = RequestHash(name, selectedWorkspace, canonical);
            workspace.BindForAgent(selectedWorkspace);
            var context = services.GetRequiredService<AgentActionContext>();
            context.Grant = actor; context.GrantId = actor.Id; context.GrantName = actor.Name;
            receipt = new() { GrantId = actor.Id, GrantName = actor.Name, WorkspaceId = selectedWorkspace,
                Action = name, IdempotencyKey = key, RequestHash = hash, ArgumentsJson = canonical };
            context.ActionId = receipt.Id;
            db.Add(receipt); await db.SaveChangesAsync(ct);
            actions.Running[receipt.Id] = 0;
        }
        finally { runtime.Writes.Release(); }

        try
        {
            // Existing application services own their write gates, version checks,
            // model-call reservations and cancellation. Never hold Writes here.
            var result = await definition.Execute(services, arguments, ct);
            if (result is FileContentHttpResult file)
                result = new { file.FileDownloadName, file.ContentType, Text = Encoding.UTF8.GetString(file.FileContents.Span) };
            var serialized = JsonSerializer.Serialize(result, Json);
            await runtime.Writes.WaitAsync(ct);
            try
            {
                // Receipt persistence must not save unrelated changes left staged by
                // a service, nor depend on its retaining our tracked receipt.
                db.ChangeTracker.Clear();
                var stored = await db.Set<AgentActionReceipt>().SingleAsync(r => r.Id == receipt.Id, ct);
                stored.Status = "completed"; stored.ResultJson = serialized; stored.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct); return View(stored, false);
            }
            finally { runtime.Writes.Release(); }
        }
        catch (Exception error)
        {
            await runtime.Writes.WaitAsync(CancellationToken.None);
            try
            {
                // Application services may have staged or saved work already. Clear
                // staged entities, record uncertainty, and never replay this key.
                db.ChangeTracker.Clear();
                var stored = await db.Set<AgentActionReceipt>().SingleAsync(r => r.Id == receipt.Id);
                stored.Status = error is OperationCanceledException ? "interrupted" : "failed";
                if (HasAcceptedConversation(stored))
                {
                    stored.Error = (error is AtlasProblem problem ? problem.Message + " " : "The delegated request could not return its final answer. ")
                        + (error is OperationCanceledException
                            ? "Atlas already accepted the response attempt linked in this receipt; it may still be running. "
                            : "The accepted response attempt is linked in this receipt. ")
                        + "Read its conversation.execution status before retrying. Repeating this action key returns this receipt and never starts another attempt.";
                }
                else stored.Error = error is AtlasProblem problem ? problem.Message : error is OperationCanceledException
                    ? "The delegated action was interrupted. Inspect Atlas state before deliberately issuing another action; this key will not run again."
                    : "The delegated action could not finish. Inspect Atlas state before deliberately retrying with another key; no automatic replay occurred.";
                stored.CompletedAt = DateTime.UtcNow; await db.SaveChangesAsync(CancellationToken.None);
            }
            finally { runtime.Writes.Release(); }
            throw;
        }
        finally { actions.Running.TryRemove(receipt.Id, out _); }
    }

    private static string RequestHash(string name, string workspace, string arguments) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + workspace + "\n" + arguments)));

    public async Task<AgentActionView> GetAsync(IntegrationGrant grant, string id, int? offset, int? length, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            await RequireControlAsync(grant, ct);
            var receipt = await db.Set<AgentActionReceipt>().SingleOrDefaultAsync(r => r.Id == id && r.GrantId == grant.Id, ct)
                ?? throw AtlasProblem.NotFound("Action receipt from this connection");
            await RecoverInterruptedAsync(receipt, ct);
            return View(receipt, true, offset, length);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<IntegrationGrant> RequireControlAsync(IntegrationGrant grant, CancellationToken ct)
    {
        var current = await RequireCurrentGrantAsync(grant, ct);
        if (!current.Capabilities.Contains("controlAtlas", StringComparer.Ordinal))
            throw new AtlasProblem(403, "Atlas control is not delegated", "Enable Full Atlas control for this connection in Settings → Connections before using operator actions.");
        return current;
    }
    private async Task<IntegrationGrant> RequireCurrentGrantAsync(IntegrationGrant grant, CancellationToken ct) =>
        await db.Set<IntegrationGrant>().AsNoTracking().SingleOrDefaultAsync(g => g.Id == grant.Id && g.TokenHash == grant.TokenHash && g.RevokedAt == null, ct)
            ?? throw GrantTokens.Unauthorized();
    private async Task RecoverInterruptedAsync(AgentActionReceipt receipt, CancellationToken ct)
    {
        if (receipt.Status != "running" || actions.Running.ContainsKey(receipt.Id)) return;
        receipt.Status = "interrupted"; receipt.CompletedAt = DateTime.UtcNow;
        receipt.Error = HasAcceptedConversation(receipt)
            ? "Atlas restarted or lost this action before recording its final answer. This receipt links the accepted response attempt; read conversation.execution for its current state. Repeating this action key never replays it."
            : "Atlas restarted or lost this action before recording its result. Inspect current state; repeating this key will never replay possibly completed work.";
        await db.SaveChangesAsync(ct);
    }

    internal static string AcceptedConversationResult(ConversationExecution execution) => JsonSerializer.Serialize(new
    {
        Kind = "conversationExecution", Accepted = true, execution.WorkspaceId, execution.ConversationId,
        ExecutionId = execution.Id, execution.UserMessageId,
        StatusAtAcceptance = execution.Status,
        NextAction = new { Action = "conversation.execution", Arguments = new { execution.ConversationId, ExecutionId = execution.Id }, execution.WorkspaceId },
        Notice = "The response attempt is saved and runs independently of this connection. Inspect its current status; do not resend the question to recover a disconnected wait."
    }, Json);

    private static bool HasAcceptedConversation(AgentActionReceipt receipt)
    {
        if (receipt.ResultJson is null) return false;
        using var document = JsonDocument.Parse(receipt.ResultJson);
        var value = document.RootElement;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("kind", out var kind) && kind.GetString() == "conversationExecution"
            && value.TryGetProperty("executionId", out var execution) && execution.ValueKind == JsonValueKind.String;
    }
    private static AgentActionView View(AgentActionReceipt receipt, bool reused, int? offset = null, int? length = null)
    {
        var content = receipt.ResultJson ?? "";
        if (offset is null && length is null && content.Length <= InlineCharacters)
            return new(receipt.Id, receipt.Action, receipt.WorkspaceId, receipt.Status, reused,
                content.Length == 0 ? null : JsonSerializer.Deserialize<JsonElement>(content), content.Length,
                null, 0, null, receipt.Error, receipt.CreatedAt, receipt.CompletedAt, receipt.GrantId, receipt.GrantName);
        var start = Math.Clamp(offset ?? 0, 0, content.Length);
        var count = Math.Clamp(length ?? InlineCharacters, 1, InlineCharacters);
        var end = Math.Min(content.Length, start + count);
        return new(receipt.Id, receipt.Action, receipt.WorkspaceId, receipt.Status, reused, null, content.Length,
            content[start..end], start, end < content.Length ? end : null, receipt.Error, receipt.CreatedAt, receipt.CompletedAt, receipt.GrantId, receipt.GrantName);
    }
    private static JsonNode Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new KeyValuePair<string, JsonNode?>(p.Name, Canonical(p.Value)))),
        JsonValueKind.Array => new JsonArray(element.EnumerateArray().Select(Canonical).ToArray()),
        _ => JsonNode.Parse(element.GetRawText())!
    };
    private static void ValidatePropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw AtlasProblem.Invalid("Duplicate action argument names are not accepted.");
                ValidatePropertyNames(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidatePropertyNames(item);
    }
}

public static class AgentActionExtensions
{
    public static IServiceCollection AddAtlasOperator(this IServiceCollection services) =>
        services.AddSingleton<AgentActionRuntime>().AddScoped<AgentActionContext>().AddScoped<AgentActionApplication>();
}
