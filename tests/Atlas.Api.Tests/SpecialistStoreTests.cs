using Atlas.Api.Specialists;
using Atlas.Api.Research;

namespace Atlas.Api.Tests;

public sealed class SpecialistStoreTests
{
    [Fact]
    public void Pinned_ancestry_and_historical_context_survive_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), "atlas-specialists-" + Guid.NewGuid());
        try
        {
            Publication initial, child, latest;
            using (var store = new SpecialistStore(path))
            {
                initial = store.Remember(new("p1", "Matter simulation", "TEST_OLD_PARENT: a grid conserves mass", Provenance: "controlled fixture"), "owner");
                child = store.Remember(new("c1", "Granular cellular automata", "TEST_CHILD: sparse chunk borders need halos",
                    Provenance: "controlled fixture", ParentSnapshotIds: [initial.SnapshotId]), "owner");
                latest = store.Remember(new("p2", "Matter simulation", "TEST_NEW_PARENT: contradict earlier result", "correction", "controlled fixture"), "owner");
                Assert.NotEqual(initial.SnapshotId, latest.SnapshotId);
            }
            using (var store = new SpecialistStore(path))
            {
                var context = store.Context(new("matter simulation cellular automata", [child.SnapshotId]));
                Assert.Contains("TEST_OLD_PARENT", context.Brief);
                Assert.Contains("TEST_CHILD", context.Brief);
                Assert.DoesNotContain("TEST_NEW_PARENT", context.Brief);
                Assert.Equal(initial.SnapshotId, Assert.Single(store.Snapshot(child.SnapshotId).Snapshot.Parents));
                Assert.Equal(2, store.History(initial.SpecialistId).Length);
                Assert.Contains("TEST_NEW_PARENT", store.Context(new("matter simulation", [latest.SnapshotId])).Brief);
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task Concurrent_publication_retains_both_results_and_exact_retries_are_idempotent()
    {
        var path = Path.Combine(Path.GetTempPath(), "atlas-specialists-" + Guid.NewGuid());
        try
        {
            using var store = new SpecialistStore(path);
            var one = new ContributionRequest("one", "Granular simulation", "Benchmark A failed", "rejectedApproach", "fixture A", "CPU");
            var two = new ContributionRequest("two", "Granular simulation", "Benchmark B passed", "benchmark", "fixture B", "GPU");
            var results = await Task.WhenAll(Task.Run(() => store.Remember(one, "owner")), Task.Run(() => store.Remember(two, "owner")));
            Assert.Equal(results[0], store.Remember(one, "owner"));
            Assert.Throws<AtlasProblem>(() => store.Remember(one with { Text = "different" }, "owner"));
            var head = Assert.Single(store.List());
            Assert.Equal(2, head.Revision);
            var context = store.Context(new("granular simulation benchmark"));
            Assert.Contains("Benchmark A failed", context.Brief);
            Assert.Contains("Benchmark B passed", context.Brief);
            Assert.Contains("externally-reported-unverified", context.Brief);
            Assert.Contains("fixture A", context.Brief);
            Assert.Contains("fixture B", context.Brief);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(store.Context(new("granular simulation", MaxCharacters: 1000)).Brief) <= 1000);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void Independent_instances_and_interrupted_paid_receipts_never_advance_the_head()
    {
        var path = Path.Combine(Path.GetTempPath(), "atlas-specialists-" + Guid.NewGuid());
        try
        {
            var first = new SpecialistRunRequest("one", "question", SnapshotIds: []);
            string session;
            using (var store = new SpecialistStore(path))
            {
                var publication = store.Remember(new("knowledge", "Matter", "Fixture", Provenance: "fixture"), "owner");
                first = first with { SnapshotIds = [publication.SnapshotId] };
                var a = store.Begin(first, "owner");
                var b = store.Begin(first with { IdempotencyKey = "two" }, "owner");
                Assert.True(a.Started && b.Started);
                Assert.NotEqual(a.Run.SessionId, b.Run.SessionId);
                session = a.Run.SessionId;
                Assert.False(store.Begin(first, "owner").Started);
                Assert.Equal(publication.SnapshotId, Assert.Single(store.List()).SnapshotId);
            }
            using (var store = new SpecialistStore(path))
            {
                Assert.Equal("interrupted", store.Status("owner", "one").Status);
                Assert.False(store.Begin(first, "owner").Started);
                var next = store.Begin(new("three", "follow-up", SessionId: session), "owner");
                Assert.Equal(first.SnapshotIds, next.Run.SnapshotIds);
                Assert.Equal(1, Assert.Single(store.List()).Revision);
            }
        }
        finally { Directory.Delete(path, true); }
    }
}
