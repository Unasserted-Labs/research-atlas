using Atlas.Api.Research;
using static Atlas.Api.Specialists.LibraryText;

namespace Atlas.Api.Specialists;

public sealed partial class SpecialistLibrary
{
    private readonly Dictionary<string, string> progress = [];

    private Execution Project(SpecialistRun run)
    {
        var plan = run.Plan ?? new Plan(run.Question, run.Mode == "chat" ? "ask" : run.Mode,
            run.SnapshotIds, run.SnapshotIds, null, null, null, null, "v1", "unknown", 120);
        Result? result = run.Status == "completed" ? new(run.Answer ?? "",
            run.Publication is null ? null : Resolve(run.Publication.SnapshotId), run.Usage) : null;
        return new(run.Id, run.SessionId, run.Actor, run.CreatedAt, run.Status, plan, result, run.Error,
            progress.GetValueOrDefault(run.Id));
    }

    private SpecialistRun Require(string id, string actor = "owner")
    {
        var run = store.FindRun(id);
        if (run is null || (actor != "owner" && run.Actor != actor)) throw AtlasProblem.NotFound("Execution");
        return run;
    }

    public Execution Status(string id, string actor = "owner")
    {
        lock (Gate) return Project(Require(id, actor));
    }

    public object Activity(int offset)
    {
        lock (Gate) return store.Runs().OrderByDescending(r => r.CreatedAt).Skip(Math.Max(0, offset)).Take(50)
            .Select(r => new { r.Id, r.SessionId, r.Actor, Created = r.CreatedAt,
                r.Status, Text = Clip(r.Question, 100), r.Mode, SnapshotId = r.Publication?.SnapshotId, r.Error }).ToArray();
    }

    public Execution[] Session(string session, int offset = 0, int limit = 20)
    {
        lock (Gate) return store.Runs().Where(t => t.SessionId == session).OrderByDescending(t => t.CreatedAt)
            .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 20)).Reverse().Select(Project).ToArray();
    }

    internal (Execution Turn, bool Dispatch) Accept(TurnRequest request, string actor, EngineInfo info)
    {
        lock (Gate)
        {
            var id = SpecialistStore.RunId(actor, Required(request.IdempotencyKey, 128));
            var fingerprint = Hash(Encode(request));
            if (store.FindRun(id) is { } saved)
            {
                if (saved.Fingerprint != fingerprint) throw AtlasProblem.Conflict("Use this idempotency key only for an exact retry.");
                return (Project(saved), false);
            }

            var session = request.SessionId ?? Guid.NewGuid().ToString();
            Execution? prior = null;
            if (request.SessionId is not null)
            {
                prior = Session(session, limit: 1).SingleOrDefault();
                if (prior?.Actor != actor) throw AtlasProblem.NotFound("Session");
                if (prior.Status is "queued" or "running") throw AtlasProblem.Conflict("Wait for the active turn or cancel it.");
            }
            var plan = Prepare(request, prior, info);
            if (plan.Mode != "remember" && store.Runs().Count(t => t.Status is "running" or "queued") >= 32)
                throw AtlasProblem.Conflict("Atlas is busy. Retry the same request later.");
            var run = new SpecialistRun(id, actor, fingerprint, session, plan.Mode, plan.Text, plan.Basis,
                DateTime.UtcNow, "queued", Plan: plan);
            if (plan.Mode != "remember")
            {
                store.SaveRun(run);
                return (Project(run), true);
            }
            var added = new Contribution(actor == "owner" ? "user report" : "external report", plan.Text,
                plan.Provenance ?? "Reported in chat", plan.Limitations ?? "Self-reported. Not independently verified.", [], []);
            var completed = Finish(run, "Recorded as an observation.", added, null);
            return (Project(completed), false);
        }
    }

    internal bool Start(string id)
    {
        lock (Gate)
        {
            var run = Require(id);
            if (run.Status != "queued") return false;
            store.SaveRun(run with { Status = "running" });
            return true;
        }
    }

    internal void Report(string id, string text)
    {
        Check(text);
        lock (Gate) progress[id] = Clip(text, 12000);
    }

    internal Execution End(string id, string status, string? error, string actor = "owner")
    {
        lock (Gate)
        {
            var run = Require(id, actor);
            progress.Remove(id);
            if (run.Status is "queued" or "running")
                store.SaveRun(store.RecoverPublication(run) ?? run with { Status = status, Error = error });
            return Status(id);
        }
    }

    internal void Complete(string id, string answer, Contribution? added, ResearchUsage? usage, CancellationToken ct)
    {
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            var run = Require(id);
            progress.Remove(id);
            if (run.Status == "running") Finish(run, answer, added, usage);
        }
    }

    private SpecialistRun Finish(SpecialistRun run, string answer, Contribution? added, ResearchUsage? usage)
    {
        Check(answer);
        Publication? published = null;
        if (added is not null)
        {
            var plan = run.Plan!;
            var snapshot = Append("learn:" + run.Id, run.Fingerprint, plan.Target!, plan.Parent, plan.Basis, run.Actor, added);
            published = new(snapshot.Id, snapshot.Revision.SpecialistId, snapshot.Revision.Version);
        }
        var finished = run with { Status = "completed", Answer = answer, Publication = published, Usage = usage };
        store.SaveRun(finished);
        return finished;
    }

    internal (Package Context, ChatTurn[] History) Inputs(Execution run)
    {
        lock (Gate)
        {
            var history = Session(run.SessionId, limit: 5).Where(t => t.Status == "completed")
                .SelectMany(t => new[] { new ChatTurn("user", Clip(t.Plan.Text, 750)),
                    new ChatTurn("assistant", Clip(t.Result!.Answer, 1250)) }).ToArray();
            return (Build(run.Plan.Text, run.Plan.Basis, 8000), history);
        }
    }
}
