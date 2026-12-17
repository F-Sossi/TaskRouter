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
        /// <summary>Thrown from GetActorsAsync when set.</summary>
        public Exception? ActorsFailure { get; init; }
        public bool ThrowOnLookup { get; init; }
        public bool ThrowOnBranchOptions { get; init; }

        /// <summary>What the actor list returns.</summary>
        public Dictionary<string, string> ListedNames { get; init; } = new() { ["user-a"] = "Avery A" };

        /// <summary>What a single-id lookup returns; includes the listed names.</summary>
        public Dictionary<string, string> LookupNames { get; init; } = [];

        public Task<IReadOnlyList<ScopeOption>> GetScopesForAsync(string actorId, CancellationToken ct = default) =>
            ThrowOnScopes
                ? throw new InvalidOperationException("Directory down.")
                : Task.FromResult(scopes);

        public Task<string?> GetDisplayNameAsync(string actorId, CancellationToken ct = default) =>
            ThrowOnLookup
                ? throw new InvalidOperationException("Directory down.")
                : Task.FromResult(
                    LookupNames.TryGetValue(actorId, out var n) ? n
                    : ListedNames.TryGetValue(actorId, out var l) ? l : null);

        /// <summary>When set, GetActorsAsync cancels it and then throws, so the caller's token
        /// becomes cancelled only at that call and every earlier call runs normally.</summary>
        public CancellationTokenSource? CancelOnActors { get; init; }

        public Task<IReadOnlyList<ActorOption>> GetActorsAsync(CancellationToken ct = default)
        {
            if (CancelOnActors is { } cts)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return GetActorsCore();
        }

        private Task<IReadOnlyList<ActorOption>> GetActorsCore() =>
            ActorsFailure is { } failure
                ? throw failure
                : Task.FromResult<IReadOnlyList<ActorOption>>(
                    [.. ListedNames.Select(kv => new ActorOption(kv.Key, kv.Value))]);

        public Task<IReadOnlyList<BranchOption>> GetBranchOptionsAsync(CancellationToken ct = default) =>
            ThrowOnBranchOptions
                ? throw new InvalidOperationException("Directory down.")
                : Task.FromResult<IReadOnlyList<BranchOption>>([new BranchOption("C200", "Mechanical")]);

        public Task<IReadOnlyList<string>> GetOrgUnitsForAsync(string actorId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<WorkflowAssignment> GetAssignmentForAsync(string? actorId, CancellationToken ct = default) =>
            Task.FromResult(WorkflowAssignment.Unassigned);
    }

    private static WorkflowSubject Cr(string id) => new("ChangeRequest", id);

    /// <summary>Puts each subject in the scope the map says, or in none. Keyed on the full
    /// subject, so the type counts as much as the id.</summary>
    private sealed class MappedSubjects : IWorkflowSubjectResolver
    {
        private readonly Dictionary<WorkflowSubject, string?> _scopeBySubject;

        private MappedSubjects(Dictionary<WorkflowSubject, string?> scopeBySubject) =>
            _scopeBySubject = scopeBySubject;

        /// <summary>Keyed on the full subject, for tests where the type matters.</summary>
        public static MappedSubjects Full(Dictionary<WorkflowSubject, string?> scopeBySubject) =>
            new(scopeBySubject);

        /// <summary>Shorthand: ids are ChangeRequest subjects.</summary>
        public MappedSubjects(Dictionary<string, string?> scopeBySubjectId) =>
            _scopeBySubject = scopeBySubjectId.ToDictionary(kv => Cr(kv.Key), kv => kv.Value);

        public bool Throw { get; init; }

        public Task<IReadOnlyDictionary<WorkflowSubject, SubjectDescriptor>> ResolveAsync(
            IReadOnlyList<WorkflowSubject> subjects, CancellationToken ct = default)
        {
            if (Throw)
            {
                throw new InvalidOperationException("Document service down.");
            }

            var result = subjects
                .Where(s => _scopeBySubject.ContainsKey(s))
                .ToDictionary(
                    s => s,
                    s => new SubjectDescriptor($"DOC-{s.SubjectId}", null, $"documents/{s.SubjectId}",
                        _scopeBySubject[s]));

            return Task.FromResult<IReadOnlyDictionary<WorkflowSubject, SubjectDescriptor>>(result);
        }
    }

    private EfWorkflowInboxClient Client(IWorkflowActorResolver directory, IWorkflowSubjectResolver subjects) =>
        new(_host.Engine, directory, subjects, NullLogger<EfWorkflowInboxClient>.Instance);

    private async Task<WorkflowTask> StartAsync(
        string subjectId, string? holder, string? branchKey = null, string subjectType = "ChangeRequest")
    {
        var run = (await _host.Engine.StartRunAsync(
            new WorkflowSubject(subjectType, subjectId), _definitionId, "user-originator")).Unwrap();
        var task = await _host.Db.WorkflowTasks.SingleAsync(t => t.Id == run.Tasks.Single().Id);

        task.AssignedToActorId = holder;
        task.AssignedBranchKey = branchKey;
        await _host.Db.SaveChangesAsync();
        return task;
    }

    [TestMethod]
    public async Task Concurrent_calls_on_one_client_share_the_context_without_overlapping()
    {
        // One scoped client serves every inbox component on a circuit, all over one DbContext.
        await StartAsync("1", "user-a");
        await StartAsync("2", "user-a");

        var client = Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G1" }));

        var calls = new List<Task>();

        for (var i = 0; i < 5; i++)
        {
            calls.Add(client.GetInboxAsync("user-a"));
            calls.Add(client.GetWorkloadAsync(Viewer));
        }

        await Task.WhenAll(calls);

        Assert.IsTrue(calls.All(c => c.IsCompletedSuccessfully));
    }

    private static readonly ScopeOption Alpha = new("G1", "Alpha");
    private static readonly ScopeOption Beta = new("G2", "Beta");

    [TestMethod]
    public async Task It_returns_tasks_on_subjects_in_the_viewers_scopes_whoever_holds_them()
    {
        var held = await StartAsync("1", "user-a");
        var unclaimed = await StartAsync("2", null, "C200");
        await StartAsync("3", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G1", ["3"] = "G9" }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEquivalent(new[] { held.Id, unclaimed.Id }, view.Items.Select(i => i.TaskId).ToList());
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

        // The resolver would throw if reached: an empty view with no exception proves
        // subject resolution was skipped.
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
    public async Task A_failing_branch_lookup_leaves_the_label_null_and_the_view_intact()
    {
        var unclaimed = await StartAsync("1", null, "C200");

        var view = await Client(
            new ScopedDirectory([Alpha]) { ThrowOnBranchOptions = true },
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        var row = view.Items.Single(i => i.TaskId == unclaimed.Id);
        Assert.IsNull(row.BranchLabel);
        Assert.AreEqual("C200", row.BranchKey);
    }

    [TestMethod]
    public async Task A_holder_the_directory_cannot_name_shows_their_raw_id()
    {
        var task = await StartAsync("1", "user-departed");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        Assert.AreEqual("user-departed", view.Items.Single(i => i.TaskId == task.Id).AssigneeName,
            "An actor the directory cannot name shows their raw id.");
    }

    [TestMethod]
    public async Task A_holder_missing_from_the_list_is_named_by_the_single_lookup()
    {
        var task = await StartAsync("1", "user-departed");

        var view = await Client(
            new ScopedDirectory([Alpha]) { LookupNames = new() { ["user-departed"] = "Dana Departed" } },
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        Assert.AreEqual("Dana Departed", view.Items.Single(i => i.TaskId == task.Id).AssigneeName);
    }

    [TestMethod]
    public async Task A_failing_single_lookup_degrades_to_the_raw_id()
    {
        var task = await StartAsync("1", "user-departed");
        var listed = await StartAsync("2", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha]) { ThrowOnLookup = true },
            new MappedSubjects(new() { ["1"] = "G1", ["2"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        Assert.AreEqual("user-departed", view.Items.Single(i => i.TaskId == task.Id).AssigneeName);
        Assert.AreEqual("Avery A", view.Items.Single(i => i.TaskId == listed.Id).AssigneeName,
            "Names fetched before the failure survive it.");
    }

    [TestMethod]
    public async Task Scope_keys_match_case_sensitively()
    {
        await StartAsync("1", "user-a");

        var view = await Client(
            new ScopedDirectory([Alpha]),
            new MappedSubjects(new() { ["1"] = "g1" }))
            .GetWorkloadAsync(Viewer);

        Assert.IsEmpty(view.Items);
    }

    [TestMethod]
    public async Task A_subject_of_another_type_with_the_same_id_is_not_matched()
    {
        var change = await StartAsync("1", "user-a");
        var other = await StartAsync("1", "user-a", subjectType: "Other");

        // Same id, different type, different scope: an id-only lookup would put both in one.
        var view = await Client(
            new ScopedDirectory([Alpha]),
            MappedSubjects.Full(new()
            {
                [Cr("1")] = "G9",
                [new WorkflowSubject("Other", "1")] = "G1",
            }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEqual(new[] { other.Id }, view.Items.Select(i => i.TaskId).ToList());
        CollectionAssert.DoesNotContain(view.Items.Select(i => i.TaskId).ToList(), change.Id);
    }

    [TestMethod]
    public async Task A_timeout_reported_as_cancellation_while_not_cancelled_degrades_to_the_raw_id()
    {
        var task = await StartAsync("1", "user-departed");

        // HttpClient reports a timeout as TaskCanceledException though nobody cancelled.
        var view = await Client(
            new ScopedDirectory([Alpha]) { ActorsFailure = new TaskCanceledException() },
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        Assert.AreEqual("user-departed", view.Items.Single(i => i.TaskId == task.Id).AssigneeName);
    }

    [TestMethod]
    public async Task Cancellation_of_the_callers_token_propagates()
    {
        await StartAsync("1", "user-departed");

        // The token is cancelled only inside GetActorsAsync, so the scope lookup, the engine
        // read and the resolver all run normally and the filter is what is under test.
        using var cts = new CancellationTokenSource();

        var client = Client(
            new ScopedDirectory([Alpha]) { CancelOnActors = cts },
            new MappedSubjects(new() { ["1"] = "G1" }));

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.GetWorkloadAsync(Viewer, cts.Token));
    }

    [TestMethod]
    public async Task A_duplicate_scope_key_is_listed_once_in_the_hosts_order()
    {
        await StartAsync("1", "user-a");

        var view = await Client(
            new ScopedDirectory([Beta, Alpha, new ScopeOption("G2", "Beta again")]),
            new MappedSubjects(new() { ["1"] = "G1" }))
            .GetWorkloadAsync(Viewer);

        CollectionAssert.AreEqual(new[] { "G2", "G1" }, view.Scopes.Select(s => s.Key).ToList());
        Assert.AreEqual("Beta", view.Scopes[0].DisplayName);
        Assert.HasCount(1, view.Items);
    }
}
