using Microsoft.EntityFrameworkCore;

using TaskRouter.Core.Abstractions;
using TaskRouter.Core.Model;
using TaskRouter.Core.Results;

namespace TaskRouter.EntityFrameworkCore;

public sealed partial class WorkflowEngine
{
    public Task<Result<Unit>> CancelTaskAsync(
        int taskId,
        string actorId,
        string? note = null,
        CancellationToken ct = default) =>
        Try.RunAsync(() => InTransactionAsync(async token =>
        {
            var task = await LoadTaskAsync(taskId, token).ConfigureAwait(false);

            await AuthorizeAsync(
                WorkflowOperation.CancelTask, task, actorId, null, null, token)
                .ConfigureAwait(false);

            if (task.Status == WorkflowTaskStatus.Completed)
            {
                throw new InvalidOperationException("Cannot cancel a completed task.");
            }

            if (task.Status == WorkflowTaskStatus.Cancelled)
            {
                throw new InvalidOperationException("Task is already cancelled.");
            }

            var now = DateTime.UtcNow;
            task.Status = WorkflowTaskStatus.Cancelled;
            task.ModifierId = actorId;
            task.Modified = now;

            Log(task.Id, "Cancelled", note, actorId, now);
            await db.SaveChangesAsync(token).ConfigureAwait(false);

            // Cancelling a parent takes its sub-workflows with it. Left running they
            // would be work nobody can reach, assigned to people, that nothing will ever
            // close — and a blocking instance would go on blocking a task that no longer
            // exists to be blocked.
            await CancelInstancesForAsync(task.Id, actorId, now, token).ConfigureAwait(false);

            await FireAsync(task, WorkflowEventKind.TaskCancelled, actorId, ct: token)
                .ConfigureAwait(false);

            // A cancelled branch is as finished as a completed one, so it may be what the fork
            // was waiting on. Every branch cancelled still converges: the convergence step is
            // where somebody decides what an empty fork means, not something to skip.
            // Before the instance check below: a fork inside a sub-workflow is not over
            // until its convergence step is.
            if (task is { ForkGroupId: not null, IsForkOrigin: false, ConvergenceTaskDefinitionId: { } convergenceId })
            {
                var convergenceDef = await db.WorkflowTaskDefinitions
                    .Include(d => d.TaskType)
                    .SingleAsync(d => d.Id == convergenceId, token).ConfigureAwait(false);

                await HandleConvergenceAsync(task, convergenceDef, actorId, now, token).ConfigureAwait(false);
            }

            // The instance may itself have been the last open thing in its own parent.
            if (task.SubWorkflowInstanceId is { } cancelledInstanceId)
            {
                await MaybeCompleteInstanceAsync(cancelledInstanceId, actorId, now, token)
                    .ConfigureAwait(false);
            }

            // A cancelled blocker unblocks its parent as surely as a finished one does.
            await RequeueIfCompletesAutomaticallyAsync(task.ParentTaskId, actorId, token)
                .ConfigureAwait(false);

            await MaybeCompleteRunAsync(task.WorkflowRunId, actorId, now, token).ConfigureAwait(false);
        }, ct));

    public Task<Result<Unit>> CancelRunAsync(
        int runId,
        string actorId,
        string? reason = null,
        CancellationToken ct = default) =>
        Try.RunAsync(() => InTransactionAsync(async token =>
        {
            await WorkflowSerialization.RunAsync(db, runId, token).ConfigureAwait(false);
            var run = await db.WorkflowRuns
                .SingleOrDefaultAsync(r => r.Id == runId, token)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Run {runId} not found.");

            // Authorized against the run's subject rather than a task: this is an act on the
            // whole run, and picking one of its tasks to authorize against would make the
            // answer depend on which one.
            await AuthorizeAsync(
                WorkflowOperation.CancelRun, null, actorId, run.Subject, null, token)
                .ConfigureAwait(false);

            if (run.Status != WorkflowRunStatus.Running)
            {
                // Refused rather than ignored. Cancelling a finished run would erase the fact
                // that it finished, and cancelling a cancelled one would re-stamp its modifier
                // and log a cancellation that did not happen.
                throw new InvalidOperationException(
                    $"Run {runId} is {run.Status}, so there is nothing to cancel.");
            }

            var now = DateTime.UtcNow;

            var openTasks = await db.WorkflowTasks
                .Where(t => t.WorkflowRunId == runId
                            && t.Status != WorkflowTaskStatus.Completed
                            && t.Status != WorkflowTaskStatus.Cancelled
                            && t.Status != WorkflowTaskStatus.Forked)
                .ToListAsync(token)
                .ConfigureAwait(false);

            foreach (var task in openTasks)
            {
                task.Status = WorkflowTaskStatus.Cancelled;
                task.ModifierId = actorId;
                task.Modified = now;

                // Against every task rather than the run, because the run has no log of its
                // own -- and a person looking at why their task vanished looks at the task.
                Log(task.Id, "Cancelled", reason, actorId, now);
            }

            // Completed tasks are left exactly as they are. Cancelling ends what is
            // outstanding; it does not rewrite what was already decided.
            run.Status = WorkflowRunStatus.Cancelled;
            run.CompletedDate = now;
            run.ModifierId = actorId;
            run.Modified = now;

            await db.SaveChangesAsync(token).ConfigureAwait(false);

            // Sub-workflows hanging off those tasks go too. Left running they are work nobody
            // can reach, assigned to people, that nothing will ever close.
            foreach (var task in openTasks)
            {
                await CancelInstancesForAsync(task.Id, actorId, now, token).ConfigureAwait(false);
            }

            // Raised against the last open task for the same reason RunCompleted is: triggers
            // are configured per task definition and there is no run-level definition to hang
            // one off.
            if (openTasks.Count > 0)
            {
                await FireAsync(openTasks[^1], WorkflowEventKind.RunCancelled, actorId, ct: token)
                    .ConfigureAwait(false);
            }
        }, ct));

    public Task<Result<Unit>> ReassignTaskAsync(
        int taskId,
        WorkflowAssignment assignment,
        string actorId,
        string? note = null,
        CancellationToken ct = default) =>
        Try.RunAsync(() => InTransactionAsync(async token =>
        {
            ArgumentNullException.ThrowIfNull(assignment);

            var task = await LoadTaskAsync(taskId, token).ConfigureAwait(false);

            await AuthorizeAsync(
                WorkflowOperation.ReassignTask, task, actorId, null, null, token)
                .ConfigureAwait(false);

            if (task.Status is WorkflowTaskStatus.Completed or WorkflowTaskStatus.Cancelled)
            {
                throw new InvalidOperationException($"Cannot reassign a {task.Status} task.");
            }

            var now = DateTime.UtcNow;

            // Single assignment path, so there is no way for one code path to
            // overwrite another's result. The original engine had two: reassigning by
            // org unit resolved a lead, and a later block silently clobbered it.
            task.AssignedToActorId = assignment.ActorId;
            task.AssignedBranchKey = assignment.BranchKey ?? task.AssignedBranchKey;
            task.ModifierId = actorId;
            task.Modified = now;

            Log(task.Id, "Reassigned",
                note ?? $"Assigned to '{assignment.ActorId}' / branch '{task.AssignedBranchKey}'.",
                actorId, now);
            await db.SaveChangesAsync(token).ConfigureAwait(false);

            await FireAsync(task, WorkflowEventKind.TaskAssigned, actorId, ct: token)
                .ConfigureAwait(false);
        }, ct));

    public Task<Result<Unit>> ClaimTaskAsync(
        int taskId,
        string actorId,
        CancellationToken ct = default) =>
        Try.RunAsync(() => InTransactionAsync(async token =>
        {
            var task = await LoadTaskAsync(taskId, token).ConfigureAwait(false);

            await AuthorizeAsync(
                WorkflowOperation.ClaimTask, task, actorId, null, null, token)
                .ConfigureAwait(false);

            if (task.Status is not (WorkflowTaskStatus.NotStarted or WorkflowTaskStatus.InProgress))
            {
                throw new InvalidOperationException(
                    $"Task {taskId} is not open ({task.Status}), so there is nothing to claim.");
            }

            if (task.AssignedToActorId == actorId)
            {
                throw new InvalidOperationException($"Task {taskId} is already yours.");
            }

            if (task.AssignedToActorId is not null)
            {
                throw AlreadyClaimed(taskId);
            }

            var now = DateTime.UtcNow;

            // Conditional, rather than setting the tracked entity and saving. The checks
            // above read a row another request may be claiming at this moment; the WHERE
            // clause is what makes "still open and still unclaimed" true at the instant of
            // the write, so of two claims at once exactly one lands. LoadTaskAsync's run
            // lock already makes them take turns, but that is a property of how the task was
            // loaded, and this must not depend on it.
            var claimed = await db.WorkflowTasks
                .Where(t => t.Id == taskId
                            && t.AssignedToActorId == null
                            && (t.Status == WorkflowTaskStatus.NotStarted
                                || t.Status == WorkflowTaskStatus.InProgress))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(t => t.AssignedToActorId, actorId)
                    .SetProperty(t => t.ModifierId, actorId)
                    .SetProperty(t => t.Modified, now), token)
                .ConfigureAwait(false);

            if (claimed == 0)
            {
                throw AlreadyClaimed(taskId);
            }

            // The tracked entity still says unclaimed. Triggers fired below are handed it,
            // and one told "this task was assigned" must see who it went to. Assigned rather
            // than reloaded: a plain property change is what the tracking checkpoint sees,
            // so a failure after this point (the save, a trigger, the commit) puts the
            // tracked task back to unclaimed along with the row. The UPDATE SaveChanges
            // sends for it writes the values already there.
            task.AssignedToActorId = actorId;
            task.ModifierId = actorId;
            task.Modified = now;

            Log(task.Id, "Claimed",
                $"Claimed by '{actorId}' / branch '{task.AssignedBranchKey}'.", actorId, now);
            await db.SaveChangesAsync(token).ConfigureAwait(false);

            await FireAsync(task, WorkflowEventKind.TaskAssigned, actorId, ct: token)
                .ConfigureAwait(false);
        }, ct));

    private static InvalidOperationException AlreadyClaimed(int taskId) =>
        new($"Task {taskId} is already claimed by someone else.");

    public Task<Result<WorkflowTaskSnapshot>> AddAdHocTaskAsync(
        int parentTaskId,
        int taskDefinitionId,
        string actorId,
        WorkflowAssignment? assignment = null,
        string? notes = null,
        CancellationToken ct = default) =>
        Try.RunAsync(() => InTransactionAsync(async token =>
        {
            var parent = await LoadTaskAsync(parentTaskId, token).ConfigureAwait(false);

            await AuthorizeAsync(
                WorkflowOperation.AddAdHocTask, parent, actorId, null, null, token)
                .ConfigureAwait(false);

            var definition = await db.WorkflowTaskDefinitions
                .Include(d => d.TaskType)
                .SingleOrDefaultAsync(d => d.Id == taskDefinitionId && !d.IsArchived, token)
                .ConfigureAwait(false)
                ?? throw new WorkflowNotFoundException(
                    "Task definition", taskDefinitionId.ToString());

            if (!definition.IsAdHoc)
            {
                throw new InvalidOperationException(
                    $"Task definition {taskDefinitionId} is not marked ad-hoc.");
            }

            if (definition.WorkflowDefinitionVersionId != parent.TaskDefinition!.WorkflowDefinitionVersionId)
                throw new InvalidOperationException("Ad-hoc task must belong to the parent's workflow version.");

            if (parent.Status is not (WorkflowTaskStatus.NotStarted or WorkflowTaskStatus.InProgress)
                || !await db.WorkflowTasks.AnyAsync(task => task.Id == parent.Id
                    && (task.Status == WorkflowTaskStatus.NotStarted || task.Status == WorkflowTaskStatus.InProgress)
                    && task.Run!.Status == WorkflowRunStatus.Running, token).ConfigureAwait(false))
                throw new InvalidOperationException("Ad-hoc tasks require an open parent in a running workflow.");

            // A terminal task is the end of the line: nothing follows it, nothing is
            // delegated from it, and nothing is added under it.
            if (parent.TaskDefinition!.IsTerminal)
            {
                throw new InvalidOperationException(
                    "Cannot add an ad-hoc task to a terminal task.");
            }

            var now = DateTime.UtcNow;

            var resolved = await ResolveAssignmentAsync(
                definition,
                assignment ?? new WorkflowAssignment(parent.AssignedToActorId, parent.AssignedBranchKey),
                parent.ToSnapshot(),
                // Raising an ad-hoc task against a named person is a decision; falling
                // back to the parent's assignee is not.
                assignment is not null ? AssignmentOrigin.Explicit : AssignmentOrigin.Inherited,
                token).ConfigureAwait(false);

            var task = await NewTaskAsync(parent.WorkflowRunId, definition, resolved, actorId, now, token).ConfigureAwait(false);
            task.ParentTaskId = parent.Id;
            task.SubWorkflowInstanceId = parent.SubWorkflowInstanceId;
            task.Notes = notes;

            db.WorkflowTasks.Add(task);
            await db.SaveChangesAsync(token).ConfigureAwait(false);

            Log(task.Id, "Created", $"Ad-hoc task under task {parent.Id}.", actorId, now);
            await db.SaveChangesAsync(token).ConfigureAwait(false);

            await TaskCreatedAsync(task, actorId, token).ConfigureAwait(false);

            return task.ToSnapshot();
        }, ct));

    public Task<Result<WorkflowRunSnapshot>> GetRunAsync(int runId, CancellationToken ct = default) =>
        Try.RunAsync(async () =>
        {
            var run = await db.WorkflowRuns
                .Include(r => r.DefinitionVersion)
                .AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false)
                ?? throw new WorkflowNotFoundException("Run", runId.ToString());

            var tasks = await LoadRunTasksAsync(runId, ct).ConfigureAwait(false);
            return run.ToSnapshot(tasks);
        });

    public Task<Result<IReadOnlyList<WorkflowRunSnapshot>>> GetRunsForSubjectAsync(
        WorkflowSubject subject,
        CancellationToken ct = default) =>
        Try.RunAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(subject);

            var runs = await db.WorkflowRuns
                .Include(r => r.DefinitionVersion)
                .AsNoTracking()
                .Where(r => r.Subject.SubjectType == subject.SubjectType
                         && r.Subject.SubjectId == subject.SubjectId
                         && !r.IsArchived)
                .OrderBy(r => r.Created)
                .ToListAsync(ct).ConfigureAwait(false);

            var result = new List<WorkflowRunSnapshot>(runs.Count);

            foreach (var run in runs)
            {
                var tasks = await LoadRunTasksAsync(run.Id, ct).ConfigureAwait(false);
                result.Add(run.ToSnapshot(tasks));
            }

            return (IReadOnlyList<WorkflowRunSnapshot>)result;
        });

    private async Task<List<WorkflowTask>> LoadRunTasksAsync(int runId, CancellationToken ct) =>
        await db.WorkflowTasks
            .Include(t => t.TaskDefinition!).ThenInclude(d => d.TaskType)
            .AsNoTracking()
            .Where(t => t.WorkflowRunId == runId)
            .OrderBy(t => t.Id)
            .ToListAsync(ct).ConfigureAwait(false);
}
