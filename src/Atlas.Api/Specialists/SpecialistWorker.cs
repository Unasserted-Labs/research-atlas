using System.Collections.Concurrent;
using System.Threading.Channels;
using Atlas.Api.Context;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using static Atlas.Api.Specialists.LibraryText;

namespace Atlas.Api.Specialists;

public sealed class SpecialistWorker(SpecialistLibrary library, SpecialistExecution preview, IResearchEngine engine, WorkRuntime runtime,
    ResearchLimits limits, GlobalSettingsStore settings, IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<SpecialistWorker> logger) : BackgroundService
{
    private readonly Channel<Execution> queue = Channel.CreateBounded<Execution>(32);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> running = new();

    // Caller identity comes exclusively from the authenticated listener or the owner route.
    public Execution Submit(TurnRequest request, string actor = "owner")
    {
        var (turn, dispatch) = library.Accept(request, actor, engine.Info);
        if (dispatch && !queue.Writer.TryWrite(turn))
            return library.End(turn.Id, "failed", "Queue unavailable. No model call was made.");
        return turn;
    }

    public Execution Cancel(string id, string actor = "owner")
    {
        var turn = library.End(id, "cancelled", "Cancelled. Provider usage may have occurred.", actor);
        if (turn.Status == "cancelled") preview.CancelActive(id);
        if (turn.Status == "cancelled" && running.TryGetValue(id, out var source))
        {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }
        return turn;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(queue.Reader.ReadAllAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stoppingToken }, RunAsync);

    private async ValueTask RunAsync(Execution turn, CancellationToken stopping)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        running[turn.Id] = source;
        try
        {
            await runtime.Executions.WaitAsync(source.Token);
            try
            {
                var plan = turn.Plan;
                var preferences = settings.Current.Research;
                var seconds = preferences.EnableDurationLimit
                    ? Math.Min(plan.Seconds, preferences.MaxDurationMinutes * 60) : plan.Seconds;
                limits.ApplyTimeout(source, seconds);
                if (!await AuthorizedAsync(turn, () => library.Start(turn.Id), source.Token)) return;

                var (answer, added, usage) = await InvokeAsync(turn, source.Token);
                await AuthorizedAsync(turn, () =>
                {
                    library.Complete(turn.Id, answer, added, usage, source.Token);
                    return true;
                }, source.Token);
            }
            finally { runtime.Executions.Release(); }
        }
        catch (OperationCanceledException)
        {
            library.End(turn.Id, stopping.IsCancellationRequested ? "interrupted" : "cancelled",
                "Stopped or timed out. Check provider usage before starting another request.");
        }
        catch (Exception error)
        {
            logger.LogWarning("Specialist execution {Id} stopped with {Type}", turn.Id, error.GetType().Name);
            library.End(turn.Id, "failed", error switch
            {
                AtlasProblem { Status: 401 or 403 } => "Authorization unavailable. Check your connection and provider.",
                AtlasProblem { Status: 400 } => "Check context limits and remove any credentials from inputs or sources.",
                AtlasProblem { Status: 409 } => "Provider, permissions or ancestry changed. Review settings and the latest snapshot.",
                _ => "Could not complete or validate this result. Check provider settings and usage before retrying."
            });
        }
        finally { running.TryRemove(turn.Id, out _); }
    }

    private async Task<bool> AuthorizedAsync(Execution turn, Func<bool> action, CancellationToken ct)
    {
        if (turn.Actor == "owner") return action();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<GrantAuthorization>();
            await auth.RequireActiveControlAsync(turn.Actor["agent:".Length..], ct);
            return action();
        }
        finally { runtime.Writes.Release(); }
    }

    // No provider read tools or delegation loop. Each authorization permits a single invocation.
    private async Task<(string Answer, Contribution? Added, ResearchUsage? Usage)> InvokeAsync(Execution turn, CancellationToken ct)
    {
        var plan = turn.Plan;
        var info = engine.Info;
        if (!info.Configured || (info.Mode, info.Model) != (plan.Provider, plan.Model))
            throw AtlasProblem.Conflict("The configured provider changed.");
        var policy = new ContextPolicy(configuration, engine, settings);
        var budget = Math.Min(settings.Current.Context.InputTokenLimit, 32768);
        var (package, history) = library.Inputs(turn);
        var instructions = package.Guidance + " " + package.Limitations;
        Task Progress(ChatProgress update, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (update.Kind is "activity" or "content" && update.Text is not null)
                library.Report(turn.Id, update.Text);
            return Task.CompletedTask;
        }
        if (plan.Mode == "ask")
        {
            var response = await engine.ChatAsync(new(plan.Text, instructions, package.Evidence, history, "ask")
            {
                AllowWebSearch = false, Progress = Progress, ExpectedProvider = info,
                InputTokenBudget = budget, OutputReserveTokens = policy.OutputReserveTokens, ModelContextTokens = policy.ModelContextTokens
            }, ct);
            return (response.Content, null, response.Usage);
        }

        var context = package.Evidence + "\nRecent discussion for orientation only, unverified:\n" + Encode(history);
        var output = await engine.ResearchAsync(new(plan.Target!, plan.Text, instructions, context)
        {
            InputTokenBudget = budget, OutputReserveTokens = policy.OutputReserveTokens,
            ModelContextTokens = policy.ModelContextTokens, ExpectedProvider = info, Progress = Progress
        }, ct);
        var demo = info.Mode == "demo";
        var claims = output.Findings.Where(f => demo || (f.SourceIndexes.Length > 0 &&
                f.SourceIndexes.All(i => i >= 0 && i < output.Sources.Count)))
            .Select(f => new Claim(f.Text, f.SourceIndexes, f.Confidence)).ToArray();
        if (claims.Length == 0) throw AtlasProblem.Invalid("No supported findings.");
        var added = new Contribution(demo ? "simulated research" : "research synthesis", output.Summary,
            $"{info.Mode} / {info.Model}", demo ? "Simulation only. No web or model calls." :
            "Source URLs were observed by the provider. Findings and summaries are interpretations. Check primary evidence.",
            claims, output.Sources.Select(s => new Reference(s.Title, s.Url, s.Excerpt)).ToArray());
        return (output.Summary, added, output.Usage);
    }
}
