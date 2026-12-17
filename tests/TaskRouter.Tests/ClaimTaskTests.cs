using System.Collections.Concurrent;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using TaskRouter.Core.Abstractions;
using TaskRouter.Core.Model;
using TaskRouter.Core.Runner;
using TaskRouter.EntityFrameworkCore;
using TaskRouter.EntityFrameworkCore.Runner;
using TaskRouter.EntityFrameworkCore.Triggers;

namespace TaskRouter.Tests;

/// <summary>
/// <see cref="IWorkflowEngine.ClaimTaskAsync"/>: taking an unclaimed task for yourself.
///
/// <para>Its own operation rather than a self-reassignment, because hosts restrict
/// reassignment to managers and the people a "Take it" button is for are not managers.
/// The case that matters most is <see cref="Two_claims_at_once_have_exactly_one_winner"/>:
/// a group workload shows the same unclaimed task to everyone in the group, so two people
/// clicking together is the ordinary case, not an edge one.</para>
/// </summary>
[TestClass]
public class ClaimTaskTests
{
    private const string Branch = "C300";

    private readonly ClaimProbe _probe = new();
    private TestHost _host = null!;
    private int _definitionId;

    [TestInitialize]
    public async Task Setup()
    {
        // withTriggers: the container is what hands out a second DbContext and engine for
        // the concurrency test, and what makes FireAsync reach a trigger at all.
        _host = await TestHost.CreateAsync(withTriggers: true, configure: services =>
        {
            services.AddSingleton(_probe);
            services.AddScoped<IWorkflowTrigger, ClaimProbeTrigger>();
        });

        _definitionId = await _host.Db.WorkflowDefinitions
            .Where(d => !d.IsSubWorkflow).Select(d => d.Id).FirstAsync();
    }

    [TestCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    /// <summary>Starts a run and leaves its entry task unclaimed in <see cref="Branch"/>.</summary>
    private async Task<WorkflowTask> UnclaimedTaskAsync(string subjectId = "1")
    {
        var run = (await _host.Engine.StartRunAsync(
            new WorkflowSubject("ChangeRequest", subjectId), _definitionId, "user-originator")).Unwrap();

        var task = await _host.Db.WorkflowTasks.SingleAsync(t => t.Id == run.Tasks.Single().Id);
        task.AssignedToActorId = null;
        task.AssignedBranchKey = Branch;
        await _host.Db.SaveChangesAsync();
        _host.Db.ChangeTracker.Clear();

        return task;
    }

    private Task<WorkflowTask> ReadAsync(int taskId) =>
        _host.Db.WorkflowTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);

    [TestMethod]
    public async Task Claiming_an_unclaimed_task_assigns_it_to_the_caller_and_keeps_its_branch()
    {
        var task = await UnclaimedTaskAsync();

        (await _host.Engine.ClaimTaskAsync(task.Id, "user-claimer")).Unwrap();

        var after = await ReadAsync(task.Id);
        Assert.AreEqual("user-claimer", after.AssignedToActorId);
        Assert.AreEqual(Branch, after.AssignedBranchKey,
            "Claiming takes the work, not the group: the branch is still where the task belongs.");
        Assert.AreEqual("user-claimer", after.ModifierId);

        var log = await _host.Db.WorkflowTaskLogs.AsNoTracking()
            .Where(l => l.TaskId == task.Id && l.Action == "Claimed").ToListAsync();
        Assert.HasCount(1, log);
        Assert.AreEqual("user-claimer", log[0].PerformedBy);
    }

    [TestMethod]
    public async Task Claiming_fires_TaskAssigned_with_the_new_holder()
    {
        var task = await UnclaimedTaskAsync();
        _host.Db.WorkflowTriggerDefinitions.Add(new TriggerDefinition
        {
            TaskDefinitionId = task.TaskDefinitionId,
            TriggerKey = ClaimProbeTrigger.TriggerKey,
            Event = WorkflowEventKind.TaskAssigned,
            Configuration = "{}",
            CreatorId = "system",
            ModifierId = "system"
        });
        await _host.Db.SaveChangesAsync();
        _host.Db.ChangeTracker.Clear();

        (await _host.Engine.ClaimTaskAsync(task.Id, "user-claimer")).Unwrap();

        var fired = _probe.Contexts.Where(c => c.Event == WorkflowEventKind.TaskAssigned).ToList();
        Assert.HasCount(1, fired);
        Assert.AreEqual("user-claimer", fired[0].Task.AssignedToActorId,
            "A trigger told about the assignment must see who it went to, not the stale "
            + "unclaimed row the engine loaded before its conditional write.");
        Assert.AreEqual(Branch, fired[0].Task.AssignedBranchKey);
    }

    [TestMethod]
    public async Task Claiming_a_task_somebody_holds_fails()
    {
        var task = await UnclaimedTaskAsync();
        await _host.Db.WorkflowTasks.Where(t => t.Id == task.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.AssignedToActorId, "user-holder"));

        var result = await _host.Engine.ClaimTaskAsync(task.Id, "user-claimer");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(result.UnwrapError().Message, "already claimed");
        Assert.AreEqual("user-holder", (await ReadAsync(task.Id)).AssignedToActorId,
            "Taking work from somebody is a reassignment, and this is not that operation.");
    }

    [TestMethod]
    [DataRow(WorkflowTaskStatus.Completed)]
    [DataRow(WorkflowTaskStatus.Cancelled)]
    [DataRow(WorkflowTaskStatus.Forked)]
    public async Task Claiming_a_task_that_is_not_open_fails(WorkflowTaskStatus status)
    {
        var task = await UnclaimedTaskAsync();
        await _host.Db.WorkflowTasks.Where(t => t.Id == task.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, status));

        var result = await _host.Engine.ClaimTaskAsync(task.Id, "user-claimer");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(result.UnwrapError().Message, "not open");
        Assert.IsNull((await ReadAsync(task.Id)).AssignedToActorId);
    }

    [TestMethod]
    public async Task Claiming_a_task_that_does_not_exist_is_not_found()
    {
        var result = await _host.Engine.ClaimTaskAsync(int.MaxValue, "user-claimer");

        Assert.IsInstanceOfType<WorkflowNotFoundException>(result.UnwrapError());
    }

    /// <summary>
    /// Two people, two DbContexts, one task, started together. Exactly one may win, and
    /// the row and the log must both agree on who.
    ///
    /// <para>Repeated over several tasks because a race that loses one time in ten
    /// passes a single attempt most of the time.</para>
    /// </summary>
    [TestMethod]
    public async Task Two_claims_at_once_have_exactly_one_winner()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var task = await UnclaimedTaskAsync(subjectId: $"race-{attempt}");

            using var first = _host.Provider!.CreateScope();
            using var second = _host.Provider!.CreateScope();
            var alice = first.ServiceProvider.GetRequiredService<IWorkflowEngine>();
            var bob = second.ServiceProvider.GetRequiredService<IWorkflowEngine>();

            var results = await Task.WhenAll(
                Task.Run(() => alice.ClaimTaskAsync(task.Id, "user-alice")),
                Task.Run(() => bob.ClaimTaskAsync(task.Id, "user-bob")));

            Assert.AreEqual(1, results.Count(r => r.IsOk),
                $"Attempt {attempt}: " + string.Join("; ",
                    results.Select(r => r.IsOk ? "ok" : r.UnwrapError().Message)));

            var winner = results[0].IsOk ? "user-alice" : "user-bob";
            Assert.AreEqual(winner, (await ReadAsync(task.Id)).AssignedToActorId);

            var claims = await _host.Db.WorkflowTaskLogs.AsNoTracking()
                .Where(l => l.TaskId == task.Id && l.Action == "Claimed")
                .Select(l => l.PerformedBy).ToListAsync();
            CollectionAssert.AreEqual(new[] { winner }, claims,
                "The loser's claim must leave no trace, or the history says two people took it.");
        }
    }

    [TestMethod]
    public async Task The_runner_client_claims_through_the_engine()
    {
        var task = await UnclaimedTaskAsync();
        var client = new EfWorkflowRunnerClient(
            _host.Db, _host.Engine,
            _host.Provider!.GetRequiredService<IWorkflowActorResolver>(),
            _host.Provider!.GetRequiredService<IWorkflowAuthorizationPolicy>());

        var ok = await client.ClaimAsync(task.Id, "user-claimer");
        var again = await client.ClaimAsync(task.Id, "user-someone-else");

        Assert.IsTrue(ok.Success, ok.Error);
        Assert.IsFalse(again.Success);
        StringAssert.Contains(again.Error, "already claimed");
    }

    /// <summary>
    /// Hosts write their own <see cref="IWorkflowRunnerClient"/>s. A new abstract member
    /// would break every one of them on upgrade, so it has to carry a body.
    /// </summary>
    [TestMethod]
    public async Task ClaimAsync_has_a_default_so_host_written_clients_still_compile()
    {
        var method = typeof(IWorkflowRunnerClient).GetMethod(nameof(IWorkflowRunnerClient.ClaimAsync))!;

        Assert.IsFalse(method.IsAbstract, "ClaimAsync must be a default interface method.");

        IWorkflowRunnerClient client = new MinimalRunnerClient();
        var result = await client.ClaimAsync(1, "user-a");
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "not supported");
    }

    // ─────────────────────────────── Fixtures ───────────────────────────────

    private sealed class ClaimProbe
    {
        public ConcurrentQueue<WorkflowTriggerContext> Contexts { get; } = new();
    }

    private sealed class ClaimProbeTrigger(ClaimProbe probe) : IWorkflowTrigger
    {
        public const string TriggerKey = "test.claim-probe";

        public string Key => TriggerKey;

        public TriggerDescriptor Describe() =>
            new(Key, "Claim probe", "Test", Enum.GetValues<WorkflowEventKind>(), []);

        public Task<string?> DescribeActionAsync(WorkflowTriggerContext context, CancellationToken ct = default) =>
            Task.FromResult<string?>("Probe " + context.Event);

        public Task ExecuteAsync(WorkflowTriggerContext context, CancellationToken ct = default)
        {
            probe.Contexts.Enqueue(context);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A host-written client that predates claiming: it implements every member that was
    /// abstract before <c>ClaimAsync</c> existed, and nothing else. Calling only the default
    /// member, so every other body is a throw.
    /// </summary>
    private sealed class MinimalRunnerClient : IWorkflowRunnerClient
    {
        private static NotSupportedException No() => new();

        public Task<IReadOnlyList<RunView>> GetRunsAsync(string subjectType, string subjectId, CancellationToken ct = default) => throw No();
        public Task<RunDetail?> GetRunAsync(int runId, string actorId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<OutcomeOption>> GetOutcomesAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<LogEntryView>> GetLogAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<ForkInfo?> GetForkInfoAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<BranchOption>> GetBranchOptionsAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<ConvergenceOption>> GetConvergenceOptionsAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<SubWorkflowOptionView>> GetSubWorkflowOptionsAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> StartSubWorkflowAsync(int taskId, int subWorkflowDefinitionId, string actorId, string? assignedActorId, string? assignedBranchKey, string? notes, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<SubWorkflowInstanceView>> GetSubWorkflowInstancesAsync(int runId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> CancelSubWorkflowAsync(int instanceId, string actorId, string? reason, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<AdHocOption>> GetAdHocOptionsAsync(int taskId, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<ActorOption>> GetActorsAsync(CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<BranchOption>> GetOrgUnitsAsync(CancellationToken ct = default) => throw No();
        public Task<RunnerResult> CompleteAsync(int taskId, string outcomeKey, string actorId, string? notes, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> CancelAsync(int taskId, string actorId, string? note, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> ReassignAsync(int taskId, string? toActorId, string? toBranchKey, string actorId, string? note, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> UpdateNotesAsync(int taskId, string? notes, string actorId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> AddAdHocAsync(int parentTaskId, int taskDefinitionId, string actorId, string? notes, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> ForkAsync(int taskId, IReadOnlyList<string> branchKeys, int convergenceTaskDefinitionId, string actorId, string? notes, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> AddBranchesAsync(Guid forkGroupId, IReadOnlyList<string> branchKeys, string actorId, string? notes, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> CompleteWithSelectiveRejectionAsync(int convergenceTaskId, string outcomeKey, IReadOnlyList<string> rejectedBranchKeys, string actorId, string? notes, CancellationToken ct = default) => throw No();
        public Task<TestRunResult> StartTestRunAsync(int workflowDefinitionVersionId, string actorId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> CancelRunAsync(int runId, string actorId, string? reason, CancellationToken ct = default) => throw No();
        public Task<IReadOnlyList<PlannedStepView>> GetPlannedStepsAsync(int runId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> PreAssignAsync(int runId, int taskDefinitionId, string assignToActorId, string? branchKey, string actorId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> RemovePreAssignmentAsync(int runId, int taskDefinitionId, string actorId, CancellationToken ct = default) => throw No();
        public Task<RunnerResult> DeleteTestRunAsync(int runId, string actorId, CancellationToken ct = default) => throw No();
    }
}
