using Microsoft.EntityFrameworkCore;

using TaskRouter.Core.Model;
using TaskRouter.EntityFrameworkCore;

namespace TaskRouter.Tests;

/// <summary>
/// <see cref="IWorkflowEngine.GetOpenTasksAsync"/>: every open task whoever holds it, for the
/// workload view. It must agree with the inbox query on what "open" means, so the cases mirror
/// <see cref="InboxTests"/>.
/// </summary>
[TestClass]
public class WorkloadEngineTests
{
    private TestHost _host = null!;
    private int _definitionId;

    [TestInitialize]
    public async Task Setup()
    {
        _host = await TestHost.CreateAsync();
        _definitionId = await _host.Db.WorkflowDefinitions
            .Where(d => !d.IsSubWorkflow).Select(d => d.Id).FirstAsync();
    }

    [TestCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    private async Task<WorkflowTask> StartAndGetEntryAsync(string subjectId)
    {
        var run = (await _host.Engine.StartRunAsync(
            new WorkflowSubject("ChangeRequest", subjectId), _definitionId, "user-originator")).Unwrap();

        return await _host.Db.WorkflowTasks.SingleAsync(t => t.Id == run.Tasks.Single().Id);
    }

    [TestMethod]
    public async Task It_returns_open_tasks_whoever_holds_them()
    {
        // mine keeps StartRunAsync's default assignment to the starting actor.
        var mine = await StartAndGetEntryAsync("1");
        var theirs = await StartAndGetEntryAsync("2");
        var unclaimed = await StartAndGetEntryAsync("3");

        theirs.AssignedToActorId = "user-worker-c200";
        unclaimed.AssignedToActorId = null;
        unclaimed.AssignedBranchKey = "C300";
        await _host.Db.SaveChangesAsync();

        var rows = (await _host.Engine.GetOpenTasksAsync()).Unwrap();
        var ids = rows.Select(r => r.TaskId).ToList();

        CollectionAssert.IsSubsetOf(new[] { mine.Id, theirs.Id, unclaimed.Id }, ids);

        var theirRow = rows.Single(r => r.TaskId == theirs.Id);
        Assert.AreEqual("user-worker-c200", theirRow.AssignedToActorId);
        Assert.IsFalse(theirRow.IsUnclaimed);

        var unclaimedRow = rows.Single(r => r.TaskId == unclaimed.Id);
        Assert.AreEqual("C300", unclaimedRow.AssignedBranchKey);
        Assert.IsTrue(unclaimedRow.IsUnclaimed);
    }

    [TestMethod]
    [DataRow(WorkflowTaskStatus.Completed)]
    [DataRow(WorkflowTaskStatus.Cancelled)]
    [DataRow(WorkflowTaskStatus.Forked)]
    public async Task It_excludes_closed_and_forked_tasks(WorkflowTaskStatus status)
    {
        var task = await StartAndGetEntryAsync("1");
        task.Status = status;
        await _host.Db.SaveChangesAsync();

        var rows = (await _host.Engine.GetOpenTasksAsync()).Unwrap();

        Assert.IsFalse(rows.Any(r => r.TaskId == task.Id), $"{status} is not open work.");
    }

    [TestMethod]
    public async Task It_excludes_archived_tasks_and_test_runs()
    {
        var archived = await StartAndGetEntryAsync("1");
        var inTest = await StartAndGetEntryAsync("2");

        archived.IsArchived = true;
        var run = await _host.Db.WorkflowRuns.SingleAsync(r => r.Id == inTest.WorkflowRunId);
        run.IsTest = true;
        await _host.Db.SaveChangesAsync();

        var ids = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Select(r => r.TaskId).ToList();

        CollectionAssert.DoesNotContain(ids, archived.Id);
        CollectionAssert.DoesNotContain(ids, inTest.Id, "An admin's experiment is not anyone's workload.");
    }

    [TestMethod]
    public async Task It_orders_by_created_first()
    {
        var first = await StartAndGetEntryAsync("1");
        var second = await StartAndGetEntryAsync("2");

        // Made newer than second although it has the lower Id: Created must beat Id.
        first.Created = second.Created.AddMinutes(1);
        await _host.Db.SaveChangesAsync();

        var ours = new[] { first.Id, second.Id };
        var ids = (await _host.Engine.GetOpenTasksAsync()).Unwrap()
            .Select(r => r.TaskId).Where(ours.Contains).ToList();

        CollectionAssert.AreEqual(new[] { second.Id, first.Id }, ids);
    }

    [TestMethod]
    public async Task It_breaks_created_ties_by_id()
    {
        var a = await StartAndGetEntryAsync("1");
        var b = await StartAndGetEntryAsync("2");
        var c = await StartAndGetEntryAsync("3");

        // Same Created on all, as every branch of a fork has: the Id tiebreak decides.
        b.Created = a.Created;
        c.Created = a.Created;
        await _host.Db.SaveChangesAsync();

        var ours = new[] { a.Id, b.Id, c.Id };
        var ids = (await _host.Engine.GetOpenTasksAsync()).Unwrap()
            .Select(r => r.TaskId).Where(ours.Contains).ToList();

        CollectionAssert.AreEqual(ours.OrderBy(i => i).ToList(), ids);
    }

    [TestMethod]
    public async Task It_marks_a_task_blocked_by_a_running_blocking_sub_workflow()
    {
        var entry = await StartAndGetEntryAsync("1");
        (await _host.Engine.CompleteTaskAsync(entry.Id, "approved", "user-originator")).Unwrap();

        var parent = await _host.Db.WorkflowTasks.SingleAsync(
            t => t.WorkflowRunId == entry.WorkflowRunId && t.Status == WorkflowTaskStatus.NotStarted);

        var before = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Single(r => r.TaskId == parent.Id);
        Assert.IsFalse(before.IsBlocked);

        var subWorkflowId = await _host.Db.WorkflowDefinitions
            .Where(d => d.IsSubWorkflow).Select(d => d.Id).SingleAsync();

        (await _host.Engine.StartSubWorkflowAsync(
            parent.Id, subWorkflowId, "user-originator",
            assignment: new TaskRouter.Core.Abstractions.WorkflowAssignment(
                "user-worker-c200", "C200"))).Unwrap();

        var after = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Single(r => r.TaskId == parent.Id);
        Assert.IsTrue(after.IsBlocked, "The parent is waiting on the sub-workflow.");
    }

    [TestMethod]
    public async Task It_agrees_with_the_inbox_query_on_a_shared_task()
    {
        var task = await StartAndGetEntryAsync("1");

        var fromInbox = (await _host.Engine.GetOpenTasksForActorAsync("user-originator", []))
            .Unwrap().Single(r => r.TaskId == task.Id);
        var fromAll = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Single(r => r.TaskId == task.Id);

        Assert.AreEqual(fromInbox, fromAll, "The two reads build the same snapshot for the same task.");
    }
}
