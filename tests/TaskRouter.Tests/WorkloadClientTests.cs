using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using TaskRouter.Core.Abstractions;
using TaskRouter.Core.Model;
using TaskRouter.EntityFrameworkCore;
using TaskRouter.EntityFrameworkCore.Runner;

namespace TaskRouter.Tests;

/// <summary>
/// <see cref="EfWorkflowInboxClient.GetWorkloadAsync"/>. The point of these tests is that the
/// view fails closed: the cases where a row is left out, or the call throws, matter as much as
/// the cases where a row appears.
/// </summary>
[TestClass]
public class WorkloadClientTests
{
    private TestHost _host = null!;
    private int _definitionId;

    private const string Viewer = "user-viewer";

    [TestInitialize]
    public async Task Setup()
    {
        _host = await TestHost.CreateAsync();
        _definitionId = await _host.Db.WorkflowDefinitions
            .Where(d => !d.IsSubWorkflow).Select(d => d.Id).FirstAsync();
    }

    [TestCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    /// <summary>A directory with fixed scopes and names, and counters for what was asked.</summary>
    private sealed class ScopedDirectory(IReadOnlyList<ScopeOption> scopes) : IWorkflowActorResolver
    {
        public bool ThrowOnScopes { get; init; }
        public bool ThrowOnActors { get; init; }
        public Dictionary<string, string> Names { get; } = new() { ["user-a"] = "Avery A" };

        public Task<IReadOnlyList<ScopeOption>> GetScopesForAsync(string actorId, CancellationToken ct = default) =>
            ThrowOnScopes
                ? throw new InvalidOperationException("Directory down.")
                : Task.FromResult(scopes);

        public Task<string?> GetDisplayNameAsync(string actorId, CancellationToken ct = default) =>
            Task.FromResult(Names.TryGetValue(actorId, out var n) ? n : null);

        public Task<IReadOnlyList<ActorOption>> GetActorsAsync(CancellationToken ct = default) =>
            ThrowOnActors
                ? throw new InvalidOperationException("Directory down.")
                : Task.FromResult<IReadOnlyList<ActorOption>>(
                    [.. Names.Select(kv => new ActorOption(kv.Key, kv.Value))]);

        public Task<IReadOnlyList<BranchOption>> GetBranchOptionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BranchOption>>([new BranchOption("C200", "Mechanical")]);

        public Task<IReadOnlyList<string>> GetOrgUnitsForAsync(string actorId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<WorkflowAssignment> GetAssignmentForAsync(string? actorId, CancellationToken ct = default) =>
            Task.FromResult(WorkflowAssignment.Unassigned);
    }

    /// <summary>Puts each subject id in the scope the map says, or in none.</summary>
    private sealed class MappedSubjects(Dictionary<string, string?> scopeBySubjectId) : IWorkflowSubjectResolver
    {
        public bool Throw { get; init; }

        public Task<IReadOnlyDictionary<WorkflowSubject, SubjectDescriptor>> ResolveAsync(
            IReadOnlyList<WorkflowSubject> subjects, CancellationToken ct = default)
        {
            if (Throw)
            {
                throw new InvalidOperationException("Document service down.");
            }

            var result = subjects
                .Where(s => scopeBySubjectId.ContainsKey(s.SubjectId))
                .ToDictionary(
                    s => s,
                    s => new SubjectDescriptor($"DOC-{s.SubjectId}", null, $"documents/{s.SubjectId}",
                        scopeBySubjectId[s.SubjectId]));

            return Task.FromResult<IReadOnlyDictionary<WorkflowSubject, SubjectDescriptor>>(result);
        }
    }

    private EfWorkflowInboxClient Client(IWorkflowActorResolver directory, IWorkflowSubjectResolver subjects) =>
        new(_host.Engine, directory, subjects, NullLogger<EfWorkflowInboxClient>.Instance);

    private async Task<WorkflowTask> StartAsync(string subjectId, string? holder, string? branchKey = null)
    {
        var run = (await _host.Engine.StartRunAsync(
            new WorkflowSubject("ChangeRequest", subjectId), _definitionId, "user-originator")).Unwrap();
        var task = await _host.Db.WorkflowTasks.SingleAsync(t => t.Id == run.Tasks.Single().Id);

        task.AssignedToActorId = holder;
        task.AssignedBranchKey = branchKey;
        await _host.Db.SaveChangesAsync();
        return task;
    }

    private static readonly ScopeOption Alpha = new("G1", "Alpha");
    private static readonly ScopeOption Beta = new("G2", "Beta");

    [TestMethod]
    public async Task It_returns_tasks_on_subjects_in_the_viewers_scopes_whoever_holds_them()
    {
        var held = await StartAsync("1", "user-a");
        var unclaimed = await StartAsync("2", null, "C200");
        var elsewhere = await StartAsync("3", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G1", ["3"] = "G9" }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEquivalent(new[] { held.Id, unclaimed.Id }, view.Items.Select(i => i.TaskId).ToList());
        CollectionAssert.DoesNotContain(view.Items.Select(i => i.TaskId).ToList(), elsewhere.Id);
        Assert.AreEqual("G1", view.Items.Single(i => i.TaskId == held.Id).ScopeKey);
    }

    [TestMethod]
    public async Task It_lists_every_scope_in_the_hosts_order_even_with_no_rows()
    {
        await StartAsync("1", "user-a");

        var view = await Client(
            new ScopedDirectory([Beta, Alpha]),
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEqual(new[] { "G2", "G1" }, view.Scopes.Select(s => s.Key).ToList());
    }

    [TestMethod]
    public async Task A_viewer_in_two_scopes_sees_both()
    {
        var one = await StartAsync("1", "user-a");
        var two = await StartAsync("2", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha, Beta]),
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G2" }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEquivalent(new[] { one.Id, two.Id }, view.Items.Select(i => i.TaskId).ToList());
    }

    [TestMethod]
    public async Task A_viewer_with_no_scopes_gets_an_empty_view()
    {
        await StartAsync("1", "user-a");

        var view = await Client(
            new ScopedDirectory([]),
            new MappedSubjects(new() { ["1"] = "G1" }) { Throw = true })
            .GetWorkloadAsync(Viewer);

        // The resolver would throw if reached: an empty view with no exception proves the
        // client stopped before reading tasks or resolving subjects.
        Assert.IsEmpty(view.Scopes);
        Assert.IsEmpty(view.Items);
    }

    [TestMethod]
    public async Task A_subject_with_no_scope_or_no_descriptor_is_left_out()
    {
        var noScope = await StartAsync("1", "user-a");
        var orphan = await StartAsync("2", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = null }))   // "2" is not described at all
            .GetWorkloadAsync(Viewer);

        var ids = view.Items.Select(i => i.TaskId).ToList();
        CollectionAssert.DoesNotContain(ids, noScope.Id);
        CollectionAssert.DoesNotContain(ids, orphan.Id);
    }

    [TestMethod]
    public async Task A_failing_subject_resolver_throws_rather_than_showing_rows()
    {
        await StartAsync("1", "user-a");

        var client = Client(new ScopedDirectory([Alpha]), new MappedSubjects([]) { Throw = true });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.GetWorkloadAsync(Viewer));
    }

    [TestMethod]
    public async Task A_failing_directory_scope_lookup_throws()
    {
        var client = Client(new ScopedDirectory([Alpha]) { ThrowOnScopes = true }, new MappedSubjects([]));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.GetWorkloadAsync(Viewer));
    }

    [TestMethod]
    public async Task Holders_are_named_and_unclaimed_rows_carry_their_unit_label()
    {
        var held = await StartAsync("1", "user-a");
        var unclaimed = await StartAsync("2", null, "C200");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        var heldRow = view.Items.Single(i => i.TaskId == held.Id);
        Assert.AreEqual("user-a", heldRow.AssignedToActorId);
        Assert.AreEqual("Avery A", heldRow.AssigneeName);
        Assert.IsFalse(heldRow.IsUnclaimed);

        var unclaimedRow = view.Items.Single(i => i.TaskId == unclaimed.Id);
        Assert.IsTrue(unclaimedRow.IsUnclaimed);
        Assert.IsNull(unclaimedRow.AssigneeName);
        Assert.AreEqual("Mechanical", unclaimedRow.BranchLabel);
        Assert.AreEqual("DOC-2", unclaimedRow.SubjectLabel);
    }

    [TestMethod]
    public async Task A_holder_the_directory_cannot_name_shows_their_raw_id()
    {
        var task = await StartAsync("1", "user-departed");

        var view = await Client(
            new ScopedDirectory([Alpha]) { ThrowOnActors = true },
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        Assert.AreEqual("user-departed", view.Items.Single(i => i.TaskId == task.Id).AssigneeName,
            "A name is cosmetic: a failed lookup degrades to the id rather than failing the view.");
    }
}
