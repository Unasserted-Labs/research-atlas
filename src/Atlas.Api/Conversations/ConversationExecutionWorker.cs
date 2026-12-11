using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

public sealed class ConversationExecutionWorker(IServiceScopeFactory scopes, WorkRuntime runtime,
    ConversationExecutionSignals signals, ResearchLimits limits, ILogger<ConversationExecutionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveAll(task => task.IsCompleted);
                var changed = signals.NextChange;
                if (active.Count < limits.Concurrency)
                {
                    var claim = await ClaimAsync(stoppingToken);
                    if (claim is not null) { active.Add(RunAsync(claim, stoppingToken)); continue; }
                }
                try { await changed.WaitAsync(TimeSpan.FromMilliseconds(200), stoppingToken); } catch (TimeoutException) { }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    private async Task<ConversationExecution?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var attempt = await db.Set<ConversationExecution>().Where(e => e.Status == "queued")
                .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).FirstOrDefaultAsync(ct);
            if (attempt is null) return null;
            attempt.Status = "running"; attempt.StartedAt = attempt.UpdatedAt = DateTime.UtcNow;
            attempt.Activity = "Preparing conversation"; attempt.Version++;
            await db.SaveChangesAsync(ct); signals.Notify(); return attempt;
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task RunAsync(ConversationExecution attempt, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var key = ConversationExecutionApplication.ExecutionKey(attempt.Id);
        runtime.Running[key] = cancellation; runtime.ActiveChats[key] = attempt.WorkspaceId;
        await using var progress = new ConversationExecutionReporter(attempt.Id, scopes, runtime, signals);
        progress.Start();
        try
        {
            using var scope = scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().BindForAgent(attempt.WorkspaceId);
            var application = scope.ServiceProvider.GetRequiredService<AtlasApplication>();
            await application.ExecuteConversationAsync(attempt, progress.ReportAsync, progress.FlushAsync, cancellation.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await FailAsync(attempt.Id, "interrupted", "The application stopped while this response was running. Retry the saved question explicitly.", "applicationShutdown", 503);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await FailAsync(attempt.Id, "stopped", "Stopped by you. You can retry this question.", "userStop", 409);
        }
        catch (Exception error)
        {
            var problem = error as AtlasProblem;
            var message = problem?.Message ?? "This response could not be saved. Retry the saved question explicitly.";
            var stage = message.StartsWith('[') && message.IndexOf(']') is > 1 and < 80 ? message[1..message.IndexOf(']')]
                : problem is ConversationTimeLimitProblem ? "ownerTimeLimit" : problem?.Status is 400 or 409 ? "preparation" : "response";
            logger.LogWarning("Conversation attempt {ExecutionId} failed at {Stage} with {ExceptionType}; provider content omitted", attempt.Id, stage, error.GetType().Name);
            await FailAsync(attempt.Id, problem is ConversationTimeLimitProblem ? "expired" : "failed", message, stage, problem?.Status ?? 500);
        }
        finally
        {
            try { await progress.FlushAsync(CancellationToken.None); }
            catch (Exception error) { logger.LogWarning("Could not flush conversation attempt {ExecutionId}: {ExceptionType}", attempt.Id, error.GetType().Name); }
            runtime.Running.TryRemove(key, out _); runtime.ActiveChats.TryRemove(key, out _); signals.Notify();
        }
    }

    private async Task FailAsync(string id, string status, string message, string stage, int failureStatus)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync();
        try
        {
            var attempt = await db.Set<ConversationExecution>().SingleOrDefaultAsync(e => e.Id == id);
            if (attempt is null || !attempt.IsActive) return;
            ConversationExecutionApplication.Complete(attempt, status, message, stage, failureStatus);
            await ConversationExecutionApplication.UpdateUserStatusUnderGateAsync(db, attempt, CancellationToken.None);
            await db.SaveChangesAsync(); signals.Notify();
        }
        finally { runtime.Writes.Release(); }
    }

    // Called before the host accepts requests. An interrupted provider request cannot
    // be resumed safely unless the provider offers that contract; never replay it.
    public static async Task RecoverAsync(AtlasDb db, CancellationToken ct = default)
    {
        var attempts = await db.Set<ConversationExecution>().Where(e => e.Status == "queued" || e.Status == "running").ToListAsync(ct);
        foreach (var attempt in attempts)
        {
            ConversationExecutionApplication.Complete(attempt, "interrupted", "The application restarted. Retry the saved question explicitly; no automatic retry was made.", "applicationRestart", 503);
            attempt.Invocations = attempt.Invocations.Select(i => i.Outcome == "running" ? i with { Outcome = "interrupted" } : i).ToArray();
            await ConversationExecutionApplication.UpdateUserStatusUnderGateAsync(db, attempt, ct);
        }
        await db.SaveChangesAsync(ct);
        foreach (var user in await db.Messages.Where(m => m.ResponseStatus == "pending").ToListAsync(ct))
            user.ResponseStatus = await db.Messages.AnyAsync(m => m.ConversationId == user.ConversationId && m.ReplyToMessageId == user.Id && m.Role == "assistant", ct) ? "completed" : "failed";
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Retain safe current snapshots without writing each token to SQLite.</summary>
internal sealed class ConversationExecutionReporter(string executionId, IServiceScopeFactory scopes,
    WorkRuntime runtime, ConversationExecutionSignals signals) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Stopwatch sinceWrite = Stopwatch.StartNew();
    private readonly CancellationTokenSource lifetime = new();
    private Task? flushing;
    private ExceptionDispatchInfo? backgroundFailure;
    private string? pendingContent;
    private DateTime? contentAt;
    private string? pendingActivity;
    private string? responseId;
    private DateTime? activityAt;
    private readonly Dictionary<int, ConversationInvocation> invocations = [];
    private bool dirty;

    public void Start() => flushing = FlushPeriodicallyAsync();

    private async Task FlushPeriodicallyAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token)) await FlushAsync(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { backgroundFailure = ExceptionDispatchInfo.Capture(error); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (flushing is not null) await flushing;
        lifetime.Dispose(); gate.Dispose();
    }

    public async Task ReportAsync(ChatProgress progress, CancellationToken ct)
    {
        backgroundFailure?.Throw();
        await gate.WaitAsync(ct);
        try
        {
            var urgent = progress.Kind == "invocation" || progress.Kind == "activity" && progress.Text != pendingActivity
                || progress.ResponseId is not null && progress.ResponseId != responseId;
            switch (progress.Kind)
            {
                case "content": pendingContent = Bound(progress.Text ?? "", 64000); contentAt = DateTime.UtcNow; break;
                case "activity": pendingActivity = Bound(progress.Text ?? "", 240); break;
                case "provider": break;
                case "invocation":
                    invocations[progress.Ordinal] = new(progress.Ordinal, progress.ResponseId, progress.Outcome ?? "running", progress.Usage);
                    break;
                default: return;
            }
            if (progress.ResponseId is not null) responseId = Bound(progress.ResponseId, 200);
            activityAt = DateTime.UtcNow; dirty = true;
            if (!urgent && sinceWrite.ElapsedMilliseconds < 200) return;
            await FlushUnderGateAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        backgroundFailure?.Throw();
        await gate.WaitAsync(ct);
        try { await FlushUnderGateAsync(ct); }
        finally { gate.Release(); }
    }

    private async Task FlushUnderGateAsync(CancellationToken ct)
    {
        if (!dirty) return;
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var attempt = await db.Set<ConversationExecution>().SingleOrDefaultAsync(e => e.Id == executionId, ct);
            if (attempt is null) return;
            // A stop freezes user-visible output. Accounting still records the actual
            // terminal provider event, even when it races with the stop request.
            if (attempt.IsActive || attempt.Status is "failed" or "interrupted" or "expired")
            {
                if (pendingActivity is not null && attempt.IsActive) attempt.Activity = pendingActivity;
                attempt.LastActivityAt = activityAt;
            }
            if (pendingContent is not null && attempt.Status != "completed"
                && (attempt.Status != "stopped" || contentAt <= attempt.CompletedAt)) attempt.PartialContent = pendingContent;
            if (responseId is not null) attempt.ProviderResponseId = responseId;
            if (invocations.Count > 0)
            {
                attempt.Invocations = attempt.Invocations.Where(i => !invocations.ContainsKey(i.Ordinal)).Concat(invocations.Values).OrderBy(i => i.Ordinal).ToArray();
                attempt.Usage = SumUsage(attempt.Invocations.Select(i => i.Usage));
            }
            attempt.UpdatedAt = DateTime.UtcNow; attempt.Version++;
            await db.SaveChangesAsync(ct); dirty = false; sinceWrite.Restart(); signals.Notify();
        }
        finally { runtime.Writes.Release(); }
    }

    internal static ResearchUsage? SumUsage(IEnumerable<ResearchUsage?> values)
    {
        var usages = values.ToArray();
        if (usages.Length == 0 || usages.All(u => u is null)) return null;
        // Missing per-call usage remains unknown, not a fabricated zero.
        return new(usages.All(u => u?.InputTokens is not null) ? usages.Sum(u => u!.InputTokens!.Value) : null,
            usages.All(u => u?.OutputTokens is not null) ? usages.Sum(u => u!.OutputTokens!.Value) : null,
            usages.All(u => u?.SearchCalls is not null) ? usages.Sum(u => u!.SearchCalls!.Value) : null);
    }

    private static string Bound(string value, int maximum) => value.Length <= maximum ? value : value[..(char.IsHighSurrogate(value[maximum - 1]) ? maximum - 1 : maximum)];
}
