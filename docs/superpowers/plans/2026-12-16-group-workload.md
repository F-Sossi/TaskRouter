# Group Workload View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a "My groups" view beside the inbox. It shows every open task on subjects in the scopes the viewer can see, grouped by scope, with claim and reassign.

**Architecture:** Two seams are extended with defaults: the directory gets `GetScopesForAsync`, and `SubjectDescriptor` gets a `ScopeKey`. The engine gets a read of all open tasks that shares its predicate with the inbox query. `EfWorkflowInboxClient.GetWorkloadAsync` filters those tasks by scope and fails closed. A new `WorkflowWorkload` Blazor component renders the result and reuses `IWorkflowRunnerClient.ReassignAsync` for its actions. The demo host gains person-to-group membership and puts both views on tabs.

**Tech Stack:** .NET 10, EF Core 10 (SQL Server), ASP.NET Core minimal APIs, Blazor and MudBlazor, MSTest 4 (integration tests against a real SQL Server).

**Spec:** `docs/superpowers/specs/2026-12-16-group-workload-design.md`

---

## Conventions (read first)

- **This repository is public.** Never write the private host's name or internals into it.
  Before **every** commit, run the private-name check from the deployment repository's
  `AGENTS.md`, gated with `if grep -q`, and commit only if it comes back clean. The pattern
  is not repeated here because the pattern itself names the host. Each commit step below
  marks where it goes with "leak gate".

- **Tests need SQL Server** at `localhost,1433` (or `WORKFLOW_TEST_CONNECTION`), with
  `SA_PASSWORD` set. Every test class gets its own database.
- **Running one class:** `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~<ClassName>"`
- **Commit message trailer:** end each commit message with
  `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- **House style:** XML doc comments explain *why*. Keep the comments around the code you
  touch, and give new public members a `<summary>` that says why they exist. Use
  `ConfigureAwait(false)` in library code. Never compare a UTC column against `DateTime.Now`.

## File map

| File | Change | Responsibility |
|---|---|---|
| `src/TaskRouter.Core/Abstractions/DirectoryTypes.cs` | modify | add `ScopeOption`; add `ScopeKey` to `SubjectDescriptor` |
| `src/TaskRouter.Core/Abstractions/HostServices.cs` | modify | `IWorkflowActorResolver.GetScopesForAsync` with a default |
| `src/TaskRouter.EntityFrameworkCore/WorkflowEngine.Inbox.cs` | modify | shared open-task query; new `GetOpenTasksAsync` |
| `src/TaskRouter.EntityFrameworkCore/IWorkflowEngine.cs` | modify | declare `GetOpenTasksAsync` |
| `src/TaskRouter.Core/Inbox/IWorkflowInboxClient.cs` | modify | `GetWorkloadAsync`, `WorkloadView`, `WorkloadItem` |
| `src/TaskRouter.EntityFrameworkCore/Runner/EfWorkflowInboxClient.cs` | modify | `GetWorkloadAsync`; shared label helpers |
| `src/TaskRouter.AspNetCore/InboxEndpoints.cs` | modify | `GET /inbox/workload` |
| `src/TaskRouter.Blazor/Http/HttpWorkflowInboxClient.cs` | modify | `GetWorkloadAsync` over HTTP |
| `src/TaskRouter.Blazor/InboxFormat.cs` | create | Waiting/Due wording shared by both views |
| `src/TaskRouter.Blazor/WorkflowInbox.razor` | modify | use `InboxFormat` |
| `src/TaskRouter.Blazor/WorkflowWorkload.razor` | create | the My groups view |
| `samples/DemoDocuments.Server/Domain/DemoDomain.cs` | modify | `PersonGroup` |
| `samples/DemoDocuments.Server/Data/DemoDbContext.cs` | modify | map `PersonGroup` |
| `samples/DemoDocuments.Server/Data/Migrations/*_PersonGroups.*` | create | demo migration |
| `samples/DemoDocuments.Server/Workflow/DemoWorkflowSeeder.cs` | modify | seed groups and memberships |
| `samples/DemoDocuments.Server/Workflow/HostAdapters.cs` | modify | `DemoDirectory.GetScopesForAsync` |
| `samples/DemoDocuments.Server/Workflow/DemoSubjectResolver.cs` | modify | fill `ScopeKey` |
| `samples/DemoDocuments.Server/Program.cs` | modify | `CreateLarRequest.GroupId` |
| `samples/DemoDocuments.Server/Components/Pages/Inbox.razor` | modify | tabs |
| `tests/TaskRouter.Tests/DirectorySeamTests.cs` | modify | defaults |
| `tests/TaskRouter.Tests/WorkloadEngineTests.cs` | create | engine read |
| `tests/TaskRouter.Tests/WorkloadClientTests.cs` | create | EF client |
| `tests/TaskRouter.Tests/DemoScopeTests.cs` | create | demo directory and resolver |
| `tests/TaskRouter.Tests/EndpointInboxTests.cs` | modify | endpoint |
| `tests/TaskRouter.Tests/HttpRunnerClientTests.cs` | modify | HTTP client |
| `tests/TaskRouter.Tests/InboxFormatTests.cs` | create | wording |
| `Directory.Build.props`, `README.md`, `docs/architecture.md`, `docs/design.md` | modify | release |

---

### Task 1: Scope seams in Core

**Files:**
- Modify: `src/TaskRouter.Core/Abstractions/DirectoryTypes.cs`
- Modify: `src/TaskRouter.Core/Abstractions/HostServices.cs` (inside `IWorkflowActorResolver`, after `GetAssignmentForAsync`)
- Test: `tests/TaskRouter.Tests/DirectorySeamTests.cs`

- [ ] **Step 1: Write the failing tests.** Append to the `DirectorySeamTests` class:

```csharp
    /// <summary>A directory written before scopes existed: it overrides nothing new.</summary>
    private sealed class PreScopeDirectory : IWorkflowActorResolver
    {
        public Task<string?> GetDisplayNameAsync(string actorId, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ActorOption>> GetActorsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActorOption>>([]);
        public Task<IReadOnlyList<BranchOption>> GetBranchOptionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BranchOption>>([]);
        public Task<IReadOnlyList<string>> GetOrgUnitsForAsync(string actorId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<WorkflowAssignment> GetAssignmentForAsync(string? actorId, CancellationToken ct = default) =>
            Task.FromResult(WorkflowAssignment.Unassigned);
    }

    [TestMethod]
    public async Task A_directory_that_predates_scopes_reports_none()
    {
        IWorkflowActorResolver directory = new PreScopeDirectory();

        Assert.IsEmpty(await directory.GetScopesForAsync("anyone"),
            "No scopes is the safe default: the workload view then shows nothing, not everything.");
    }

    [TestMethod]
    public void A_subject_descriptor_built_positionally_has_no_scope()
    {
        var descriptor = new SubjectDescriptor("CR-1", "Title", "documents/1");

        Assert.IsNull(descriptor.ScopeKey);
    }
```

Add `using TaskRouter.Core.Model;` at the top if the file lacks it, for `WorkflowAssignment`.

- [ ] **Step 2: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~DirectorySeamTests"`
Expected: build error. `GetScopesForAsync` is not defined, and `SubjectDescriptor` has no `ScopeKey`.

- [ ] **Step 3: Implement.** In `DirectoryTypes.cs`, replace the `SubjectDescriptor` record line and add `ScopeOption`:

```csharp
/// <summary>
/// A grouping of subjects the host scopes visibility by: a permission group, a department, a
/// programme. The key is opaque to the engine, and the name is the host's.
///
/// <para>Not an org unit. An org unit is where a <i>task</i> is routed; a scope is what a
/// <i>subject</i> belongs to. The two are independent, and the workload view shows both.</para>
/// </summary>
public sealed record ScopeOption(string Key, string DisplayName);
```

```csharp
/// <param name="ScopeKey">
/// Which <see cref="ScopeOption"/> the subject is in, or null if it is in none or the host
/// cannot say. Appended with a default because hosts construct this positionally. A null keeps
/// the subject out of the workload view, which fails closed: nothing says the viewer may see
/// it.
/// </param>
public sealed record SubjectDescriptor(string? Label, string? Subtitle, string? Url, string? ScopeKey = null);
```

(Keep the existing `<summary>` above the record and put the `<param>` after it.)

In `HostServices.cs`, inside `IWorkflowActorResolver`, after `GetAssignmentForAsync`:

```csharp
    /// <summary>
    /// The scopes whose subjects this actor may see, in the order the workload view should
    /// list them.
    ///
    /// <para><b>Exactly the scopes the person may open, no more.</b> Scopes are usually
    /// permissions, and the workload view shows other people's tasks in every scope returned
    /// here. Inheritance, "admins see everything", and similar rules are the host's; the library
    /// applies none of its own.</para>
    ///
    /// <para>Defaults to none, so that a directory written before scopes existed keeps
    /// compiling and its workload view shows nothing rather than everything. Unlike the rest of
    /// this seam, a failure here is not degraded: the workload view surfaces it as an
    /// error.</para>
    /// </summary>
    Task<IReadOnlyList<ScopeOption>> GetScopesForAsync(
        string actorId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScopeOption>>([]);
```

- [ ] **Step 4: Run the tests and confirm they pass.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~DirectorySeamTests"`
Expected: all pass.

- [ ] **Step 5: Commit.**

```bash
git add src/TaskRouter.Core/Abstractions tests/TaskRouter.Tests/DirectorySeamTests.cs
# leak gate (see Conventions); commit only if clean
git commit -m "Add scope seams: directory scopes and a subject's scope key

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 2: Engine read of every open task

**Files:**
- Modify: `src/TaskRouter.EntityFrameworkCore/WorkflowEngine.Inbox.cs`
- Modify: `src/TaskRouter.EntityFrameworkCore/IWorkflowEngine.cs` (after `GetOpenTasksForActorAsync`, around line 157)
- Create: `tests/TaskRouter.Tests/WorkloadEngineTests.cs`

- [ ] **Step 1: Write the failing tests.** Create `tests/TaskRouter.Tests/WorkloadEngineTests.cs`:

```csharp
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
        var mine = await StartAndGetEntryAsync("1");
        var theirs = await StartAndGetEntryAsync("2");
        var unclaimed = await StartAndGetEntryAsync("3");

        theirs.AssignedToActorId = "user-worker-c200";
        unclaimed.AssignedToActorId = null;
        unclaimed.AssignedBranchKey = "C300";
        await _host.Db.SaveChangesAsync();

        var ids = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Select(r => r.TaskId).ToList();

        CollectionAssert.IsSubsetOf(new[] { mine.Id, theirs.Id, unclaimed.Id }, ids);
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
    public async Task It_orders_by_created_then_id()
    {
        var first = await StartAndGetEntryAsync("1");
        var second = await StartAndGetEntryAsync("2");

        // Same Created on both, as every branch of a fork has: the Id tiebreak decides.
        second.Created = first.Created;
        await _host.Db.SaveChangesAsync();

        var ids = (await _host.Engine.GetOpenTasksAsync()).Unwrap().Select(r => r.TaskId).ToList();

        Assert.IsLessThan(ids.IndexOf(second.Id), ids.IndexOf(first.Id));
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
```

- [ ] **Step 2: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~WorkloadEngineTests"`
Expected: build error, because `GetOpenTasksAsync` is not defined.

- [ ] **Step 3: Implement.** In `IWorkflowEngine.cs`, after `GetOpenTasksForActorAsync`:

```csharp
    /// <summary>
    /// Every open task, whoever holds it, oldest first, for the workload view. "Open" means
    /// exactly what it means in <see cref="GetOpenTasksForActorAsync"/>, because both share one
    /// query. Unfiltered by scope: the engine cannot know what a subject belongs to, so the
    /// caller filters.
    /// </summary>
    Task<Result<IReadOnlyList<InboxTaskSnapshot>>> GetOpenTasksAsync(CancellationToken ct = default);
```

In `WorkflowEngine.Inbox.cs`, restructure the class body:

1. Rename the body of `GetOpenTasksForActorAsync` (everything from `var rows = await db.WorkflowTasks` to the final `return`) into a new private method:

```csharp
    /// <summary>
    /// The open-task query both reads share, so the predicate cannot drift between them.
    /// <paramref name="narrow"/> adds the caller's assignee filter, or nothing.
    /// </summary>
    private async Task<IReadOnlyList<InboxTaskSnapshot>> ReadOpenTasksAsync(
        Func<IQueryable<WorkflowTask>, IQueryable<WorkflowTask>> narrow, CancellationToken ct)
    {
        var open = db.WorkflowTasks
            .AsNoTracking()
            // (keep the positive-status-list comment here)
            .Where(t => (t.Status == WorkflowTaskStatus.NotStarted
                         || t.Status == WorkflowTaskStatus.InProgress)
                        && !t.IsArchived
                        && !t.Run!.IsTest);

        var rows = await narrow(open)
            // (keep the run-status and ThenBy(Id) comments here)
            .OrderBy(t => t.Created).ThenBy(t => t.Id)
            .Select(t => new InboxRow( /* unchanged projection */ ))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        // ... unchanged: candidateIds, blockedTaskIds query, and the final mapping to
        // InboxTaskSnapshot, returning IReadOnlyList<InboxTaskSnapshot> ...
    }
```

Move the existing projection, the blocked-task query, and the snapshot mapping **verbatim**, with their comments. The only edits are the `narrow(open)` split and returning the list directly rather than casting.

2. Make the two public reads call it:

```csharp
    public Task<Result<IReadOnlyList<InboxTaskSnapshot>>> GetOpenTasksForActorAsync(
        string actorId,
        IReadOnlyList<string> branchKeys,
        CancellationToken ct = default) =>
        Try.RunAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
            ArgumentNullException.ThrowIfNull(branchKeys);

            // (keep the existing comment on blanks and Distinct)
            var units = branchKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList();

            return await ReadOpenTasksAsync(
                tasks => tasks.Where(t => t.AssignedToActorId == actorId
                                          || (t.AssignedToActorId == null
                                              && t.AssignedBranchKey != null
                                              && units.Contains(t.AssignedBranchKey))),
                ct).ConfigureAwait(false);
        });

    public Task<Result<IReadOnlyList<InboxTaskSnapshot>>> GetOpenTasksAsync(
        CancellationToken ct = default) =>
        Try.RunAsync(() => ReadOpenTasksAsync(tasks => tasks, ct));
```

If `Try.RunAsync` cannot infer the type from a method group returning `Task<IReadOnlyList<…>>`, write `Try.RunAsync(async () => await ReadOpenTasksAsync(tasks => tasks, ct).ConfigureAwait(false))`.

Also update the class's summary comment: "The inbox query" becomes "The inbox and workload queries".

- [ ] **Step 4: Run the new tests and the inbox tests, and confirm they pass.** The inbox tests prove the refactor kept behaviour.

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~WorkloadEngineTests|FullyQualifiedName~InboxTests"`
Expected: all pass.

- [ ] **Step 5: Commit.**

```bash
git add src/TaskRouter.EntityFrameworkCore/WorkflowEngine.Inbox.cs src/TaskRouter.EntityFrameworkCore/IWorkflowEngine.cs tests/TaskRouter.Tests/WorkloadEngineTests.cs
# leak gate (see Conventions); commit only if clean
git commit -m "Add GetOpenTasksAsync, sharing the inbox query's predicate

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 3: Inbox client: `GetWorkloadAsync`

**Files:**
- Modify: `src/TaskRouter.Core/Inbox/IWorkflowInboxClient.cs`
- Modify: `src/TaskRouter.EntityFrameworkCore/Runner/EfWorkflowInboxClient.cs`
- Modify: `src/TaskRouter.Blazor/Http/HttpWorkflowInboxClient.cs` (a stub that throws in this task; the real call comes in Task 5, so the solution keeps building)
- Create: `tests/TaskRouter.Tests/WorkloadClientTests.cs`

- [ ] **Step 1: Add the contract types.** These are needed before the tests compile. Append to `IWorkflowInboxClient.cs`. Inside the interface:

```csharp
    /// <summary>
    /// Every open task on a subject in a scope this actor can see, whoever holds it: the
    /// "My groups" view.
    ///
    /// <para><b>Fails closed, unlike <see cref="GetInboxAsync"/>.</b> Scopes are usually
    /// permissions, so a row whose scope cannot be established is left out, and a resolver or
    /// directory failure throws rather than degrading. An inbox under raw keys is visibly
    /// wrong; a workload that drops its filter is invisibly wrong.</para>
    /// </summary>
    Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default);
```

After `InboxItem`:

```csharp
/// <summary>
/// The workload: the scopes the actor can see, in the host's order, and the open tasks in
/// them. A scope with no rows is still listed, so "nothing to do" reads differently from
/// "missing".
/// </summary>
public sealed record WorkloadView(IReadOnlyList<ScopeOption> Scopes, IReadOnlyList<WorkloadItem> Items);

/// <summary>
/// One row of the workload. The same reading of a task as <see cref="InboxItem"/>, plus which
/// scope its subject is in and who holds it. A separate record because the two views answer
/// different questions, and this record is a seam a host may construct positionally.
/// </summary>
/// <param name="AssigneeName">The holder's display name, or their raw actor id if the
/// directory cannot name them. Null when unclaimed.</param>
public sealed record WorkloadItem(
    int TaskId,
    string TaskLabel,
    string WorkflowName,
    string SubjectLabel,
    string? SubjectSubtitle,
    string SubjectUrl,
    string ScopeKey,
    string? AssignedToActorId,
    string? AssigneeName,
    string? BranchKey,
    string? BranchLabel,
    bool IsUnclaimed,
    bool IsBlocked,
    DateTime Created,
    DateTime? DueDate,
    DateTime? OverdueFiredAt);
```

Add `using TaskRouter.Core.Abstractions;` to the file.

In `HttpWorkflowInboxClient.cs`, add a temporary member so the solution builds (Task 5 replaces it):

```csharp
    public Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default) =>
        throw new NotSupportedException("Implemented in Task 5.");
```

- [ ] **Step 2: Write the failing tests.** Create `tests/TaskRouter.Tests/WorkloadClientTests.cs`:

```csharp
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
```

There is no engine call counter. The throwing resolver in `A_viewer_with_no_scopes_gets_an_empty_view` already proves the client returns before reading tasks.

- [ ] **Step 3: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~WorkloadClientTests"`
Expected: build error, because `EfWorkflowInboxClient` does not implement `GetWorkloadAsync`.

- [ ] **Step 4: Implement.** In `EfWorkflowInboxClient.cs`:

1. Extract the branch-label block from `GetInboxAsync` into a helper, and call it from `GetInboxAsync`. Replace the inline `branchLabels` dictionary and its `if (rows.Any(...)) { try ... }` with `var branchLabels = await BranchLabelsAsync(rows.Any(r => r.AssignedBranchKey is not null), ct).ConfigureAwait(false);`:

```csharp
    /// <summary>
    /// What the org units are called. One directory call, and only when a row carries a key.
    /// Fails soft: an unlabelled unit shows its raw key, which is worse than a name and far
    /// better than no list.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> BranchLabelsAsync(bool needed, CancellationToken ct)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!needed)
        {
            return labels;
        }

        try
        {
            foreach (var option in await actors.GetBranchOptionsAsync(ct).ConfigureAwait(false))
            {
                labels[option.Key] = option.DisplayName;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The directory failed; org units will show raw keys.");
        }

        return labels;
    }
```

2. Add the holder-name helper:

```csharp
    /// <summary>
    /// What each holder is called. One list call, then a single lookup for each id the list
    /// lacked, because a host's actor list may leave out people who have left but still hold
    /// work. Fails soft to the raw id: a name is cosmetic.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> ActorNamesAsync(
        IReadOnlyCollection<string> actorIds, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        if (actorIds.Count == 0)
        {
            return names;
        }

        try
        {
            foreach (var option in await actors.GetActorsAsync(ct).ConfigureAwait(false))
            {
                names[option.ActorId] = option.DisplayName;
            }

            foreach (var id in actorIds.Where(id => !names.ContainsKey(id)))
            {
                if (await actors.GetDisplayNameAsync(id, ct).ConfigureAwait(false) is { } name)
                {
                    names[id] = name;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The directory failed; workload holders will show raw ids.");
        }

        return names;
    }
```

3. Add the method:

```csharp
    public async Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);

        // Not wrapped: a directory that cannot say what the viewer may see must not be read as
        // "nothing", and must never be read as "everything".
        var scopes = await actors.GetScopesForAsync(actorId, ct).ConfigureAwait(false);

        if (scopes.Count == 0)
        {
            return new WorkloadView([], []);
        }

        var allowed = scopes.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);

        var rows = (await engine.GetOpenTasksAsync(ct).ConfigureAwait(false)).Unwrap();

        if (rows.Count == 0)
        {
            return new WorkloadView(scopes, []);
        }

        // Not wrapped either, and this is the difference from GetInboxAsync. There, a failed
        // lookup leaves rows under raw keys: visibly degraded. Here the scope is the filter,
        // so without it the only choices are showing rows the viewer may not be allowed to see
        // or showing none and implying there is no work. Throwing is the honest answer.
        var described = await subjects
            .ResolveAsync([.. rows.Select(r => r.Subject).Distinct()], ct)
            .ConfigureAwait(false);

        var visible = rows
            .Select(r => (Row: r, Found: described.GetValueOrDefault(r.Subject)))
            .Where(x => x.Found?.ScopeKey is { } key && allowed.Contains(key))
            .ToList();

        if (visible.Count == 0)
        {
            return new WorkloadView(scopes, []);
        }

        var names = await ActorNamesAsync(
            [.. visible.Select(x => x.Row.AssignedToActorId).OfType<string>().Distinct()], ct)
            .ConfigureAwait(false);

        var branchLabels = await BranchLabelsAsync(
            visible.Any(x => x.Row.AssignedBranchKey is not null), ct).ConfigureAwait(false);

        return new WorkloadView(scopes,
        [
            .. visible.Select(x => new WorkloadItem(
                TaskId: x.Row.TaskId,
                TaskLabel: x.Row.Label,
                WorkflowName: x.Row.WorkflowName,
                SubjectLabel: x.Found!.Label ?? x.Row.Subject.ToString(),
                SubjectSubtitle: x.Found.Subtitle,
                SubjectUrl: x.Found.Url ?? string.Empty,
                ScopeKey: x.Found.ScopeKey!,
                AssignedToActorId: x.Row.AssignedToActorId,
                AssigneeName: x.Row.AssignedToActorId is { } holder
                    ? names.GetValueOrDefault(holder, holder)
                    : null,
                BranchKey: x.Row.AssignedBranchKey,
                BranchLabel: x.Row.AssignedBranchKey is { } key
                             && branchLabels.TryGetValue(key, out var label) ? label : null,
                IsUnclaimed: x.Row.IsUnclaimed,
                IsBlocked: x.Row.IsBlocked,
                Created: x.Row.Created,
                DueDate: x.Row.DueDate,
                OverdueFiredAt: x.Row.OverdueFiredAt)),
        ]);
    }
```

Add a third bullet to the class summary: "**Which scopes the actor may see and which scope each subject is in**, for the workload view, which fails closed where the inbox degrades."

- [ ] **Step 5: Run the new tests and the inbox client tests, and confirm they pass.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~WorkloadClientTests|FullyQualifiedName~InboxClientTests"`
Expected: all pass.

- [ ] **Step 6: Commit.**

```bash
git add src/TaskRouter.Core/Inbox src/TaskRouter.EntityFrameworkCore/Runner/EfWorkflowInboxClient.cs src/TaskRouter.Blazor/Http/HttpWorkflowInboxClient.cs tests/TaskRouter.Tests/WorkloadClientTests.cs
# leak gate (see Conventions); commit only if clean
git commit -m "Add GetWorkloadAsync to the inbox client; fails closed on scope

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 4: Demo host: group membership and scopes

**Files:**
- Modify: `samples/DemoDocuments.Server/Domain/DemoDomain.cs` (after `class Person`)
- Modify: `samples/DemoDocuments.Server/Data/DemoDbContext.cs`
- Create: the migration under `samples/DemoDocuments.Server/Data/Migrations/`
- Modify: `samples/DemoDocuments.Server/Workflow/DemoWorkflowSeeder.cs` (`SeedOrgAsync` and its caller)
- Modify: `samples/DemoDocuments.Server/Workflow/HostAdapters.cs` (`DemoDirectory`)
- Modify: `samples/DemoDocuments.Server/Workflow/DemoSubjectResolver.cs`
- Modify: `samples/DemoDocuments.Server/Program.cs` (`CreateLarRequest` and the create endpoint)
- Create: `tests/TaskRouter.Tests/DemoScopeTests.cs`

- [ ] **Step 1: Write the failing tests.** Create `tests/TaskRouter.Tests/DemoScopeTests.cs`:

```csharp
using System.Globalization;

using Microsoft.EntityFrameworkCore;

using DemoDocuments.Server.Domain;
using DemoDocuments.Server.Workflow;

using TaskRouter.Core.Model;

namespace TaskRouter.Tests;

/// <summary>The demo's answers to the scope seams: groups by membership, documents by GroupId.</summary>
[TestClass]
public class DemoScopeTests
{
    private TestHost _host = null!;

    [TestInitialize]
    public async Task Setup() => _host = await TestHost.CreateAsync();

    [TestCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    [TestMethod]
    public async Task The_seed_puts_one_person_in_two_groups_and_leaves_one_in_none()
    {
        var directory = new DemoDirectory(_host.Db);

        Assert.HasCount(2, await directory.GetScopesForAsync("user-worker-c200"));
        Assert.IsEmpty(await directory.GetScopesForAsync("user-unassigned"));
    }

    [TestMethod]
    public async Task Scopes_are_named_and_ordered_by_name()
    {
        var scopes = await new DemoDirectory(_host.Db).GetScopesForAsync("user-division-head");

        CollectionAssert.AreEqual(
            scopes.Select(s => s.DisplayName).OrderBy(n => n, StringComparer.Ordinal).ToList(),
            scopes.Select(s => s.DisplayName).ToList());
    }

    [TestMethod]
    public async Task A_documents_scope_is_its_group()
    {
        var group = await _host.Db.Groups.OrderBy(g => g.Id).FirstAsync();
        var doc = new ChangeRequest
        {
            Title = "Scoped", DocNumber = "CR-SCOPE", Originator = "user-originator",
            CreatorId = "user-originator", GroupId = group.Id
        };
        _host.Db.Documents.Add(doc);
        await _host.Db.SaveChangesAsync();

        var subject = new WorkflowSubject("ChangeRequest", doc.Id.ToString(CultureInfo.InvariantCulture));
        var described = await new DemoSubjectResolver(_host.Db).ResolveAsync([subject]);

        Assert.AreEqual(group.Id.ToString(CultureInfo.InvariantCulture), described[subject].ScopeKey);
    }
}
```

- [ ] **Step 2: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~DemoScopeTests"`
Expected: the first two tests fail (the default returns no scopes), and the third fails with `ScopeKey` null.

- [ ] **Step 3: Add the entity and mapping.** In `DemoDomain.cs`, after `Person`:

```csharp
/// <summary>
/// Which groups a person belongs to. Many-to-many on purpose: the workload view exists for
/// people who share work across several groups, and a single foreign key on Person could not
/// show that.
/// </summary>
public class PersonGroup
{
    public required string ActorId { get; set; }
    public int GroupId { get; set; }
}
```

In `DemoDbContext.cs`, add `public DbSet<PersonGroup> PersonGroups => Set<PersonGroup>();` after `People`, and in `OnModelCreating`, after the `Person` block:

```csharp
        modelBuilder.Entity<PersonGroup>(e =>
        {
            e.HasKey(x => new { x.ActorId, x.GroupId });
            e.Property(x => x.ActorId).HasMaxLength(200);
            e.HasOne<Group>().WithMany().HasForeignKey(x => x.GroupId);
        });
```

- [ ] **Step 4: Generate the migration.**

Run:
```bash
dotnet tool list -g | grep -q dotnet-ef || dotnet tool install -g dotnet-ef --version 10.*
dotnet ef migrations add PersonGroups --project samples/DemoDocuments.Server --output-dir Data/Migrations
```
Expected: three files change: `*_PersonGroups.cs`, `*_PersonGroups.Designer.cs`, and an updated `DemoDbContextModelSnapshot.cs`. Open `*_PersonGroups.cs` and confirm it **only** creates `PersonGroups` with its PK, its FK to `Groups`, and an index on `GroupId`. If it touches any workflow table, stop and investigate.

- [ ] **Step 5: Seed groups and memberships.** In `DemoWorkflowSeeder.cs`, add a method below `SeedOrgAsync`:

```csharp
    /// <summary>
    /// Groups and who is in them, for the workload view. Separate from SeedOrgAsync, and
    /// idempotent on its own, so a database seeded before memberships existed gets them too.
    ///
    /// Shapes the view needs to exercise: one person in two groups, a group with members but
    /// no documents (it must still be listed as "0 open"), and one person in none.
    /// </summary>
    private static async Task SeedGroupsAsync(DemoDbContext db, CancellationToken ct)
    {
        if (await db.PersonGroups.AnyAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        foreach (var name in new[] { "Project Alpha", "Project Beta", "Facilities" })
        {
            if (!await db.Groups.AnyAsync(g => g.Name == name, ct).ConfigureAwait(false))
            {
                db.Groups.Add(new Group { Name = name });
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var id = await db.Groups.ToDictionaryAsync(g => g.Name, g => g.Id, ct).ConfigureAwait(false);
        int alpha = id["Project Alpha"], beta = id["Project Beta"], facilities = id["Facilities"];

        db.PersonGroups.AddRange(
            new PersonGroup { ActorId = "user-originator", GroupId = alpha },
            new PersonGroup { ActorId = "user-originator", GroupId = beta },
            new PersonGroup { ActorId = "user-division-head", GroupId = alpha },
            new PersonGroup { ActorId = "user-division-head", GroupId = beta },
            new PersonGroup { ActorId = "user-division-head", GroupId = facilities },
            new PersonGroup { ActorId = "user-lead-c100", GroupId = alpha },
            new PersonGroup { ActorId = "user-worker-c100", GroupId = alpha },
            new PersonGroup { ActorId = "user-lead-c200", GroupId = beta },
            new PersonGroup { ActorId = "user-worker-c200", GroupId = alpha },
            new PersonGroup { ActorId = "user-worker-c200", GroupId = beta },
            new PersonGroup { ActorId = "user-lead-c300", GroupId = beta },
            new PersonGroup { ActorId = "user-worker-c300", GroupId = facilities });
            // user-unassigned: deliberately in no group.

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
```

Find where `SeedOrgAsync(db, ct)` is called (`grep -n "SeedOrgAsync(" samples/DemoDocuments.Server/Workflow/DemoWorkflowSeeder.cs`) and add `await SeedGroupsAsync(db, ct).ConfigureAwait(false);` on the line after it. Leave the existing `db.Groups.Add(new Group { Name = "Project Alpha" });` in `SeedOrgAsync` as it is; `SeedGroupsAsync` skips names that already exist.

- [ ] **Step 6: Answer the seams.** In `HostAdapters.cs`, inside `DemoDirectory`, after `GetAssignmentForAsync`:

```csharp
    /// <summary>
    /// The groups this person is a member of. The demo has no group hierarchy or admin rule;
    /// a host that does applies it here, because the library applies none.
    /// </summary>
    public async Task<IReadOnlyList<ScopeOption>> GetScopesForAsync(
        string actorId, CancellationToken ct = default)
    {
        var groups = await db.PersonGroups
            .AsNoTracking()
            .Where(pg => pg.ActorId == actorId)
            .Join(db.Groups, pg => pg.GroupId, g => g.Id, (pg, g) => new { g.Id, g.Name })
            .OrderBy(g => g.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. groups.Select(g => new ScopeOption(g.Id.ToString(CultureInfo.InvariantCulture), g.Name))];
    }
```

Add `using System.Globalization;` to `HostAdapters.cs` if missing.

In `DemoSubjectResolver.cs`:
- Change the projection to `.Select(d => new { d.Id, d.DocNumber, d.Title, d.GroupId })`.
- Change the descriptor to:

```csharp
                resolved[subject] = new SubjectDescriptor(
                    Label: doc.DocNumber,
                    Subtitle: doc.Title,
                    Url: $"documents/{doc.Id}",
                    // The group the document belongs to. A document with none is in no
                    // scope, and stays out of every workload view.
                    ScopeKey: doc.GroupId?.ToString(CultureInfo.InvariantCulture));
```

- Add `using System.Globalization;`.

- [ ] **Step 7: Put new documents in a group.** In `Program.cs`, append a parameter to the record: `LarUrgency? Urgency, List<string>? SectionCodes, int? GroupId = null);`. In the create endpoint, add this line to the `new ChangeRequest { ... }` initializer:

```csharp
        // The first group when none is named, so a document created through the demo always
        // appears in somebody's workload. A real host makes the user choose.
        GroupId = request.GroupId
                  ?? await db.Groups.OrderBy(g => g.Id).Select(g => (int?)g.Id).FirstOrDefaultAsync(),
```

- [ ] **Step 8: Run the tests and confirm they pass**, including the schema guard.

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~DemoScopeTests|FullyQualifiedName~MigrationTests"`
Expected: all pass. `MigrationTests` proves the migration matches the model.

- [ ] **Step 9: Commit.**

```bash
git add samples/DemoDocuments.Server tests/TaskRouter.Tests/DemoScopeTests.cs
# leak gate (see Conventions); commit only if clean
git commit -m "Demo: group membership, scopes from groups, documents in a group

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 5: Endpoint and HTTP client

**Files:**
- Modify: `src/TaskRouter.AspNetCore/InboxEndpoints.cs` (after `/inbox/org-units`)
- Modify: `src/TaskRouter.Blazor/Http/HttpWorkflowInboxClient.cs` (replace the Task 3 stub)
- Modify: `tests/TaskRouter.Tests/EndpointInboxTests.cs`
- Modify: `tests/TaskRouter.Tests/HttpRunnerClientTests.cs`

- [ ] **Step 1: Write the failing tests.** Append to `EndpointInboxTests`:

```csharp
    /// <summary>Puts subject "1" in the viewer's first group, through the demo's own data.</summary>
    private static async Task PutSubjectOneInGroupOfAsync(EndpointTestHost host, string actorId)
    {
        var groupId = await host.Db.PersonGroups
            .Where(pg => pg.ActorId == actorId).Select(pg => pg.GroupId).FirstAsync();

        host.Db.Documents.Add(new DemoDocuments.Server.Domain.ChangeRequest
        {
            Title = "Scoped", DocNumber = "CR-1", Originator = "user-originator",
            CreatorId = "user-originator", GroupId = groupId
        });
        await host.Db.SaveChangesAsync();
    }

    [TestMethod]
    public async Task The_workload_requires_an_actor()
    {
        var (host, _) = await StartAsync();
        await using var _h = host;

        var response = await host.Client.GetAsync("/workflow/inbox/workload");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task The_workload_is_the_authenticated_actors_and_ignores_a_named_one()
    {
        var (host, taskId) = await StartAsync();
        await using var _h = host;

        // The run was started on subject "1", which is document 1 in this fresh database.
        await PutSubjectOneInGroupOfAsync(host, "user-worker-c200");

        // A member sees the task, which is held by someone else.
        var member = await host.Client.SendAsync(
            host.Request(HttpMethod.Get, "/workflow/inbox/workload", "user-worker-c200"));
        Assert.AreEqual(HttpStatusCode.OK, member.StatusCode);
        StringAssert.Contains(await member.Content.ReadAsStringAsync(), $"\"taskId\":{taskId}");

        // A person in no group does not, even when naming a member in the query string.
        var outsider = await host.Client.SendAsync(
            host.Request(HttpMethod.Get, "/workflow/inbox/workload?actorId=user-worker-c200", "user-unassigned"));
        Assert.AreEqual(HttpStatusCode.OK, outsider.StatusCode);
        Assert.DoesNotContain($"\"taskId\":{taskId}", await outsider.Content.ReadAsStringAsync());
    }
```

Before running, check that the document the test adds really gets Id 1: `EndpointTestHost` builds a fresh database, so it should. If the seeder already creates documents, then instead of assuming Id 1, start the run in the test on the new document's id, using `host.Engine.StartRunAsync(new WorkflowSubject("ChangeRequest", doc.Id.ToString()), ...)`, after creating the document.

Append to `HttpRunnerClientTests`, next to the existing inbox round-trip test (around line 218):

```csharp
    [TestMethod]
    public async Task The_workload_round_trips_over_HTTP()
    {
        var inbox = new HttpWorkflowInboxClient(_host.Client);

        // _actor holds the task on subject "500"; put that document in one of _actor's groups.
        var groupId = await _host.Db.Groups.OrderBy(g => g.Id).Select(g => g.Id).FirstAsync();
        _host.Db.PersonGroups.Add(new DemoDocuments.Server.Domain.PersonGroup { ActorId = _actor, GroupId = groupId });
        var doc = new DemoDocuments.Server.Domain.ChangeRequest
        {
            Title = "Wire", DocNumber = "CR-500", Originator = "user-a", CreatorId = "user-a", GroupId = groupId
        };
        _host.Db.Documents.Add(doc);
        await _host.Db.SaveChangesAsync();

        var run = (await _host.Engine.StartRunAsync(
            new WorkflowSubject("ChangeRequest", doc.Id.ToString()),
            await _host.Db.WorkflowDefinitions.Where(d => !d.IsSubWorkflow).Select(d => d.Id).FirstAsync(),
            "user-a")).Unwrap();

        var view = await inbox.GetWorkloadAsync(_actor);

        Assert.IsTrue(view.Scopes.Any(s => s.Key == groupId.ToString()));
        var row = view.Items.Single(i => i.TaskId == run.Tasks.Single().Id);
        Assert.AreEqual("CR-500", row.SubjectLabel);
        Assert.AreEqual(groupId.ToString(), row.ScopeKey);
    }

    [TestMethod]
    public async Task A_failed_workload_request_throws_rather_than_reading_as_empty()
    {
        var wrong = new HttpWorkflowInboxClient(_host.Client, prefix: "/no-such-prefix");

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => wrong.GetWorkloadAsync(_actor));
    }
```

If `_actor` is already in a group through the seed, the `PersonGroup` insert hits a duplicate key. Guard it with `if (!await _host.Db.PersonGroups.AnyAsync(pg => pg.ActorId == _actor && pg.GroupId == groupId))`.

- [ ] **Step 2: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~EndpointInboxTests|FullyQualifiedName~HttpRunnerClientTests"`
Expected: the new tests fail. The routes return 404, and the HTTP client throws `NotSupportedException`.

- [ ] **Step 3: Implement.** In `InboxEndpoints.cs`, after the `/inbox/org-units` mapping:

```csharp
        // The workload: open tasks on subjects in the actor's scopes, whoever holds them.
        // Takes no actor or scope from the caller: what anyone may see is the host's
        // directory's answer about the authenticated actor, so nobody can ask for another
        // person's groups by naming them.
        group.MapGet("/inbox/workload", async (
            HttpContext http,
            [FromServices] IWorkflowInboxClient client,
            [FromServices] IWorkflowEndpointActorAccessor accessor,
            CancellationToken ct) =>
        {
            if (WorkflowEndpointActor.Resolve(http, accessor, out var actorId) is { } failure)
            {
                return failure;
            }

            return Results.Ok(await client.GetWorkloadAsync(actorId, ct).ConfigureAwait(false));
        });
```

In `HttpWorkflowInboxClient.cs`, add a field after `_unitsUrl` and replace the stub:

```csharp
    private readonly string _workloadUrl = $"{http.RelativePrefix(prefix)}/inbox/workload";
```

```csharp
    /// <summary>
    /// The workload over HTTP. Throws on failure for the same reason the inbox does, and more
    /// so: an empty workload reads as "nobody in your groups has anything to do".
    /// </summary>
    public async Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default)
    {
        var response = await http.GetAsync(_workloadUrl, ct).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<WorkloadView>(ct).ConfigureAwait(false)
               ?? throw new HttpRequestException($"{_workloadUrl} returned a null body.");
    }
```

- [ ] **Step 4: Run the tests and confirm they pass.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~EndpointInboxTests|FullyQualifiedName~HttpRunnerClientTests|FullyQualifiedName~EndpointRouteTests"`
Expected: all pass. `EndpointRouteTests` may list every route. If it fails because of the new route, add `/inbox/workload` to its expected list.

- [ ] **Step 5: Commit.**

```bash
git add src/TaskRouter.AspNetCore/InboxEndpoints.cs src/TaskRouter.Blazor/Http/HttpWorkflowInboxClient.cs tests/TaskRouter.Tests
# leak gate (see Conventions); commit only if clean
git commit -m "Add GET /inbox/workload and the HTTP client's workload read

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 6: Shared Waiting/Due wording

**Files:**
- Create: `src/TaskRouter.Blazor/InboxFormat.cs`
- Modify: `src/TaskRouter.Blazor/WorkflowInbox.razor` (delete `Waited`, `DueIn` and `DueCell` from `@code`; call `InboxFormat`)
- Create: `tests/TaskRouter.Tests/InboxFormatTests.cs`

- [ ] **Step 1: Write the failing tests.**

```csharp
using TaskRouter.Blazor;

namespace TaskRouter.Tests;

[TestClass]
public class InboxFormatTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    [DataRow(-3 * 24 * 60, "3d")]
    [DataRow(-5 * 60, "5h")]
    [DataRow(0, "1m")]
    public void Waiting_reads_in_the_largest_whole_unit(int minutesFromNow, string expected) =>
        Assert.AreEqual(expected, InboxFormat.Waited(Now.AddMinutes(minutesFromNow), Now));

    [TestMethod]
    public void Due_reads_overdue_or_due_in() 
    {
        Assert.AreEqual("2d overdue", InboxFormat.DueCell(Now.AddDays(-2), null, Now));
        Assert.AreEqual("due in 3d", InboxFormat.DueCell(Now.AddDays(3).AddMinutes(1), null, Now));
    }

    [TestMethod]
    public void An_escalation_survives_a_removed_deadline() =>
        Assert.AreEqual("escalated", InboxFormat.DueCell(null, Now.AddDays(-1), Now));

    [TestMethod]
    public void No_deadline_and_no_escalation_is_a_dash() =>
        Assert.AreEqual("—", InboxFormat.DueCell(null, null, Now));
}
```

- [ ] **Step 2: Run them and confirm they fail.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~InboxFormatTests"`
Expected: build error, because `InboxFormat` does not exist.

- [ ] **Step 3: Implement.** Create `src/TaskRouter.Blazor/InboxFormat.cs` by moving the three helpers out of `WorkflowInbox.razor` **with their doc comments**. Add an explicit `now` parameter so they can be tested, and give the two callers' overloads a default of `DateTime.UtcNow`:

```csharp
namespace TaskRouter.Blazor;

/// <summary>
/// How long a task has waited and when it is due, worded identically in the inbox and the
/// workload view so the two tabs read the same. Every input is UTC and is compared against a
/// UTC <c>now</c>; <c>DateTime.Now</c> compiles and is wrong by the host's offset.
/// </summary>
internal static class InboxFormat
{
    public static string Waited(DateTime created) => Waited(created, DateTime.UtcNow);

    public static string Waited(DateTime created, DateTime now)
    {
        var age = now - created;

        return age.TotalDays >= 1 ? $"{(int)age.TotalDays}d"
            : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h"
            : $"{Math.Max(1, (int)age.TotalMinutes)}m";
    }

    public static string DueCell(DateTime? due, DateTime? escalatedAt) =>
        DueCell(due, escalatedAt, DateTime.UtcNow);

    // (paste the existing DueCell <summary> here: why one helper, why the marker is history)
    public static string DueCell(DateTime? due, DateTime? escalatedAt, DateTime now)
    {
        var escalated = escalatedAt is not null;

        if (due is not { } d)
        {
            return escalated ? "escalated" : "—";
        }

        return escalated ? $"{DueIn(d, now)} · escalated" : DueIn(d, now);
    }

    private static string DueIn(DateTime due, DateTime now)
    {
        var remaining = due - now;

        if (remaining < TimeSpan.Zero)
        {
            var over = remaining.Negate();

            return over.TotalDays >= 1 ? $"{(int)over.TotalDays}d overdue"
                : over.TotalHours >= 1 ? $"{(int)over.TotalHours}h overdue"
                : "overdue";
        }

        return remaining.TotalDays >= 1 ? $"due in {(int)remaining.TotalDays}d"
            : remaining.TotalHours >= 1 ? $"due in {(int)remaining.TotalHours}h"
            : $"due in {Math.Max(1, (int)remaining.TotalMinutes)}m";
    }
}
```

In `WorkflowInbox.razor`, replace `@Waited(context.Created)` with `@InboxFormat.Waited(context.Created)` and `@DueCell(context.DueDate, context.OverdueFiredAt)` with `@InboxFormat.DueCell(context.DueDate, context.OverdueFiredAt)`. Then delete the `Waited`, `DueIn` and `DueCell` methods from its `@code`.

- [ ] **Step 4: Run the tests and confirm they pass.**

Run: `dotnet test tests/TaskRouter.Tests --filter "FullyQualifiedName~InboxFormatTests|FullyQualifiedName~InboxLinkTests"`
Expected: all pass.

- [ ] **Step 5: Commit.**

```bash
git add src/TaskRouter.Blazor/InboxFormat.cs src/TaskRouter.Blazor/WorkflowInbox.razor tests/TaskRouter.Tests/InboxFormatTests.cs
# leak gate (see Conventions); commit only if clean
git commit -m "Move the inbox's Waiting/Due wording into a shared, tested helper

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 7: `WorkflowWorkload` component

**Files:**
- Create: `src/TaskRouter.Blazor/WorkflowWorkload.razor`

There is no bUnit harness in this repo. The component's data logic was tested through the client in Tasks 3 and 5, and its rendering is checked by hand in Task 9.

- [ ] **Step 1: Confirm the imports.** `_Imports.razor` already brings in `MudBlazor`, `TaskRouter.Core.Abstractions` and `TaskRouter.Core.Inbox`, so the component adds only `TaskRouter.Core.Runner`. Remove the two redundant `@using` lines from the top of the file below.

- [ ] **Step 2: Create the component.** `src/TaskRouter.Blazor/WorkflowWorkload.razor`:

```razor
@using TaskRouter.Core.Abstractions
@using TaskRouter.Core.Inbox
@using TaskRouter.Core.Runner
@implements IDisposable

@inject IWorkflowInboxClient Inbox
@inject IWorkflowRunnerClient Runner
@inject IDialogService Dialogs
@inject NavigationManager Nav

@*
    Every open task on the documents in the viewer's groups, and who holds it.

    The companion of WorkflowInbox, not a replacement: the inbox is "what is waiting on me",
    this is "what is going on in the work I share". A host puts the two side by side, usually
    as tabs. Each stands alone.

    Actions go through IWorkflowRunnerClient.ReassignAsync, so the host's ReassignTask policy
    decides who may claim or reassign. Buttons are not hidden in advance, because there is no
    "may I?" query; a refusal shows as an error, as it does in the runner.
*@

<MudStack Spacing="3">
    @if (_error is not null)
    {
        <MudAlert Severity="Severity.Error" Dense="true"
                  ShowCloseIcon="true" CloseIconClicked="@(() => _error = null)">
            @_error
        </MudAlert>
    }

    @if (_loading)
    {
        <MudProgressCircular Indeterminate="true" />
    }
    else if (_loadFailed)
    {
        @* The alert above says why. No list: an empty one would claim nobody has work. *@
    }
    else if (_view.Scopes.Count == 0)
    {
        <MudAlert Severity="Severity.Info" Dense="true">You aren't in any groups.</MudAlert>
    }
    else
    {
        <MudExpansionPanels MultiExpansion="true" Elevation="1">
            @foreach (var scope in _view.Scopes)
            {
                var rows = RowsIn(scope.Key);
                var filter = _filters.GetValueOrDefault(scope.Key);
                var shown = filter is null ? rows : rows.Where(r => HolderKey(r) == filter).ToList();

                <MudExpansionPanel Expanded="true">
                    <TitleContent>
                        <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="2">
                            <MudText Typo="Typo.subtitle1">@scope.DisplayName</MudText>
                            <MudText Typo="Typo.caption" Class="mud-text-secondary">@Summary(rows)</MudText>
                        </MudStack>
                    </TitleContent>
                    <ChildContent>
                        @if (rows.Count == 0)
                        {
                            <MudText Typo="Typo.body2" Class="mud-text-secondary">Nothing open.</MudText>
                        }
                        else
                        {
                            <MudStack Row="true" Wrap="Wrap.Wrap" Spacing="1" Class="mb-2">
                                @foreach (var holder in Holders(rows))
                                {
                                    <MudChip T="string" Size="Size.Small"
                                             Color="@(holder.Key == UnclaimedKey ? Color.Warning : Color.Default)"
                                             Variant="@(filter == holder.Key ? Variant.Filled : Variant.Outlined)"
                                             OnClick="@(() => ToggleFilter(scope.Key, holder.Key))">
                                        @holder.Label @holder.Count
                                    </MudChip>
                                }
                            </MudStack>

                            <MudTable Items="shown" Dense="true" Hover="true" Elevation="0"
                                      AllowUnsorted="false" T="WorkloadItem">
                                <HeaderContent>
                                    <MudTh><MudTableSortLabel SortBy="@(new Func<WorkloadItem, object?>(i => i.TaskLabel))" T="WorkloadItem">Task</MudTableSortLabel></MudTh>
                                    <MudTh><MudTableSortLabel SortBy="@(new Func<WorkloadItem, object?>(i => i.SubjectLabel))" T="WorkloadItem">Document</MudTableSortLabel></MudTh>
                                    <MudTh><MudTableSortLabel SortBy="@(new Func<WorkloadItem, object?>(i => i.AssigneeName ?? ""))" T="WorkloadItem">Assignee</MudTableSortLabel></MudTh>
                                    @* (Created, TaskId), as in WorkflowInbox: Created alone is not a
                                       total order, and rows would reshuffle between refreshes. *@
                                    <MudTh><MudTableSortLabel SortBy="@(new Func<WorkloadItem, object?>(i => (i.Created, i.TaskId)))" T="WorkloadItem"
                                                              InitialDirection="SortDirection.Ascending">Waiting</MudTableSortLabel></MudTh>
                                    <MudTh><MudTableSortLabel SortBy="@(new Func<WorkloadItem, object?>(i => (i.DueDate ?? DateTime.MaxValue, i.TaskId)))" T="WorkloadItem">Due</MudTableSortLabel></MudTh>
                                    @if (AllowActions)
                                    {
                                        <MudTh />
                                    }
                                </HeaderContent>
                                <RowTemplate>
                                    <MudTd DataLabel="Task">
                                        <MudStack Row="true" Spacing="1" AlignItems="AlignItems.Center">
                                            <MudLink Href="@Link(context.SubjectUrl)" Underline="Underline.Hover"
                                                     Disabled="@string.IsNullOrEmpty(context.SubjectUrl)">
                                                @context.TaskLabel
                                            </MudLink>
                                            @if (context.IsBlocked)
                                            {
                                                <MudChip T="string" Size="Size.Small" Variant="Variant.Outlined"
                                                         title="Waiting on a sub-workflow. Open it to see what.">Blocked</MudChip>
                                            }
                                        </MudStack>
                                        <MudText Typo="Typo.caption" Class="mud-text-secondary">@context.WorkflowName</MudText>
                                    </MudTd>
                                    <MudTd DataLabel="Document">
                                        <MudText Typo="Typo.body2">@context.SubjectLabel</MudText>
                                        @if (!string.IsNullOrWhiteSpace(context.SubjectSubtitle))
                                        {
                                            <MudText Typo="Typo.caption" Class="mud-text-secondary">@context.SubjectSubtitle</MudText>
                                        }
                                    </MudTd>
                                    <MudTd DataLabel="Assignee">
                                        @if (context.IsUnclaimed)
                                        {
                                            <MudText Typo="Typo.body2" Color="Color.Warning">
                                                Unclaimed@(UnitSuffix(context))
                                            </MudText>
                                        }
                                        else
                                        {
                                            @(context.AssignedToActorId == ActorId ? "You" : context.AssigneeName)
                                        }
                                    </MudTd>
                                    <MudTd DataLabel="Waiting">@InboxFormat.Waited(context.Created)</MudTd>
                                    <MudTd DataLabel="Due">
                                        <MudText Typo="Typo.body2"
                                                 Color="@(context.DueDate is { } due && due < DateTime.UtcNow ? Color.Error : Color.Default)">
                                            @InboxFormat.DueCell(context.DueDate, context.OverdueFiredAt)
                                        </MudText>
                                    </MudTd>
                                    @if (AllowActions)
                                    {
                                        <MudTd>
                                            <MudStack Row="true" Spacing="1" Justify="Justify.FlexEnd">
                                                @if (context.IsUnclaimed)
                                                {
                                                    <MudButton Size="Size.Small" Variant="Variant.Outlined" Color="Color.Primary"
                                                               Disabled="@_busy" OnClick="@(() => TakeAsync(context))">Take it</MudButton>
                                                }
                                                <MudTooltip Text="Reassign">
                                                    <MudIconButton Icon="@Icons.Material.Filled.SwapHoriz" Size="Size.Small"
                                                                   Disabled="@_busy" OnClick="@(() => ReassignAsync(context))" />
                                                </MudTooltip>
                                            </MudStack>
                                        </MudTd>
                                    }
                                </RowTemplate>
                            </MudTable>
                        }
                    </ChildContent>
                </MudExpansionPanel>
            }
        </MudExpansionPanels>
    }
</MudStack>

@code {
    /// <summary>Whose groups to show. A host with authentication passes the signed-in user.</summary>
    [Parameter, EditorRequired] public string ActorId { get; set; } = string.Empty;

    /// <summary>Raised with the open-row count after every load, so a host can badge a tab.</summary>
    [Parameter] public EventCallback<int> OnCountChanged { get; set; }

    /// <summary>Raised after a successful claim or reassign. A host refreshes its inbox from
    /// this, because a claimed task has just become the viewer's.</summary>
    [Parameter] public EventCallback OnChanged { get; set; }

    /// <summary>False draws no action column, for a read-only report.</summary>
    [Parameter] public bool AllowActions { get; set; } = true;

    /// <summary>The chip and filter key for unclaimed rows. Empty, because the engine refuses
    /// a blank actor id, so no real holder can collide with it.</summary>
    private const string UnclaimedKey = "";

    private WorkloadView _view = new([], []);
    private readonly Dictionary<string, string> _filters = new(StringComparer.Ordinal);
    private string? _error;
    private bool _loading = true;
    private bool _loadFailed;
    private bool _busy;
    private string _loadedFor = string.Empty;

    /// <summary>One load at a time, for the same reason as WorkflowInbox: two concurrent loads
    /// against an EF DbContext throw.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The runner's reassign dialog size, so the dialog looks the same from both.</summary>
    private static readonly DialogOptions SmallDialog =
        new() { MaxWidth = MaxWidth.Small, FullWidth = true };

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedFor == ActorId)
        {
            return;
        }

        _loadedFor = ActorId;
        _filters.Clear();
        await LoadAsync();
    }

    /// <summary>Re-polls. Public so a host can refresh after something elsewhere changes.</summary>
    public async Task RefreshAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        if (string.IsNullOrWhiteSpace(ActorId))
        {
            _view = new([], []);
            _loading = false;
            return;
        }

        await _gate.WaitAsync();
        try
        {
            _loading = true;
            _loadFailed = false;
            _view = await Inbox.GetWorkloadAsync(ActorId);
        }
        catch (Exception ex)
        {
            // Never an empty list in place of an error: "nobody has any work" is a claim.
            _error = ex.Message;
            _loadFailed = true;
            _view = new([], []);
        }
        finally
        {
            _loading = false;
            _gate.Release();
        }

        await OnCountChanged.InvokeAsync(_view.Items.Count);
    }

    private List<WorkloadItem> RowsIn(string scopeKey) =>
        [.. _view.Items.Where(i => i.ScopeKey == scopeKey)];

    private static string HolderKey(WorkloadItem item) => item.AssignedToActorId ?? UnclaimedKey;

    private static string Summary(IReadOnlyCollection<WorkloadItem> rows)
    {
        var unclaimed = rows.Count(r => r.IsUnclaimed);
        var overdue = rows.Count(r => r.DueDate is { } due && due < DateTime.UtcNow);

        return $"{rows.Count} open · {unclaimed} unclaimed · {overdue} overdue";
    }

    private sealed record Holder(string Key, string Label, int Count);

    /// <summary>Unclaimed first, then by how much each person holds, then by name.</summary>
    private IEnumerable<Holder> Holders(IEnumerable<WorkloadItem> rows) =>
        rows.GroupBy(HolderKey)
            .Select(g => new Holder(
                g.Key,
                g.Key == UnclaimedKey ? "Unclaimed"
                    : g.Key == ActorId ? "You"
                    : g.First().AssigneeName ?? g.Key,
                g.Count()))
            .OrderBy(h => h.Key == UnclaimedKey ? 0 : 1)
            .ThenByDescending(h => h.Count)
            .ThenBy(h => h.Label, StringComparer.OrdinalIgnoreCase);

    private void ToggleFilter(string scopeKey, string holderKey)
    {
        if (_filters.GetValueOrDefault(scopeKey) == holderKey)
        {
            _filters.Remove(scopeKey);
        }
        else
        {
            _filters[scopeKey] = holderKey;
        }
    }

    private static string UnitSuffix(WorkloadItem item) =>
        (item.BranchLabel ?? item.BranchKey) is { } unit ? $" · {unit}" : string.Empty;

    /// <summary>Kept under the app's base, as WorkflowInbox does; see AppRelativeUrl.</summary>
    private string Link(string subjectUrl) =>
        AppRelativeUrl.From(subjectUrl, new Uri(Nav.BaseUri).AbsolutePath);

    /// <summary>Claims an unclaimed task for the viewer, leaving its org unit as it is.</summary>
    private Task TakeAsync(WorkloadItem item) =>
        PerformAsync(() => Runner.ReassignAsync(
            item.TaskId, ActorId, item.BranchKey, ActorId, "Taken from the group workload."));

    private async Task ReassignAsync(WorkloadItem item)
    {
        var parameters = new DialogParameters<RunnerReassignDialog>
        {
            { x => x.TaskLabel, item.TaskLabel },
            { x => x.Actors, await Runner.GetActorsAsync() },
            { x => x.OrgUnits, await Runner.GetOrgUnitsAsync() },
            { x => x.CurrentActorId, item.AssignedToActorId },
            { x => x.CurrentBranchKey, item.BranchKey }
        };

        var dialog = await Dialogs.ShowAsync<RunnerReassignDialog>("Reassign task", parameters, SmallDialog);
        var result = await dialog.Result;

        if (result is { Canceled: false, Data: WorkflowRunner.ReassignRequest request })
        {
            await PerformAsync(() => Runner.ReassignAsync(
                item.TaskId, request.ActorId, request.BranchKey, ActorId, request.Note));
        }
    }

    private async Task PerformAsync(Func<Task<RunnerResult>> action)
    {
        _busy = true;
        _error = null;
        try
        {
            var result = await action();

            if (!result.Success)
            {
                _error = result.Error ?? "The change was refused.";
                return;
            }

            await LoadAsync();
            await OnChanged.InvokeAsync();
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    public void Dispose() => _gate.Dispose();
}
```

- [ ] **Step 3: Build.**

Run: `dotnet build src/TaskRouter.Blazor 2>&1 | tail -3`
Expected: `0 Error(s)`, and no new warnings. If MudBlazor rejects an attribute (for example `Wrap` on `MudStack`, or `OnClick` on `MudChip`), check how `WorkflowInbox.razor` and `WorkflowRunner.razor` use that component and match them. Don't add a package.

- [ ] **Step 4: Commit.**

```bash
git add src/TaskRouter.Blazor/WorkflowWorkload.razor
# leak gate (see Conventions); commit only if clean
git commit -m "Add the WorkflowWorkload component: open work in the viewer's groups

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 8: Demo page tabs

**Files:**
- Modify: `samples/DemoDocuments.Server/Components/Pages/Inbox.razor`

- [ ] **Step 1: Replace the description text and the `<WorkflowInbox .../>` line** with:

```razor
    <MudTabs Elevation="0" Rounded="true" PanelClass="pt-4">
        <MudTabPanel Text="Mine" BadgeData="@(_mine > 0 ? _mine : null)" BadgeColor="Color.Info">
            <MudText Typo="Typo.body2" Class="mud-text-secondary mb-3">
                Everything open and waiting on you, oldest first, including unclaimed work in your
                section. Click a task to open the document and act on it.
            </MudText>
            <WorkflowInbox @ref="_inbox" ActorId="@_actorId" OnCountChanged="@(c => _mine = c)" />
        </MudTabPanel>
        <MudTabPanel Text="My groups" BadgeData="@(_groups > 0 ? _groups : null)" BadgeColor="Color.Default">
            <MudText Typo="Typo.body2" Class="mud-text-secondary mb-3">
                Every open task on the documents in your groups, and who has it. Take unclaimed
                work, or reassign it to balance the load.
            </MudText>
            <WorkflowWorkload ActorId="@_actorId" OnCountChanged="@(c => _groups = c)"
                              OnChanged="RefreshInboxAsync" />
        </MudTabPanel>
    </MudTabs>
```

Remove the `<MudBadge Content="_count" .../>` next to the heading, because the tabs carry the counts now. In `@code`, replace `private int _count;` with:

```csharp
    private int _mine;
    private int _groups;
    private WorkflowInbox? _inbox;

    /// <summary>A claimed task has just become the viewer's, so Mine is stale.</summary>
    private async Task RefreshInboxAsync()
    {
        if (_inbox is not null)
        {
            await _inbox.RefreshAsync();
        }
    }
```

- [ ] **Step 2: Build.**

Run: `dotnet build samples/DemoDocuments.Server 2>&1 | tail -3`
Expected: `0 Error(s)`. If `BadgeData` doesn't accept `int?` in this MudBlazor version, use `BadgeData="@_mine"` together with `BadgeDot="false"`, matching the version's `MudTabPanel` API (check by hovering or reading the package XML docs).

- [ ] **Step 3: Commit.**

```bash
git add samples/DemoDocuments.Server/Components/Pages/Inbox.razor
# leak gate (see Conventions); commit only if clean
git commit -m "Demo: My tasks page shows Mine and My groups as tabs

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

---

### Task 9: Verify end to end in the demo

- [ ] **Step 1: Run the whole suite.**

Run: `dotnet test tests/TaskRouter.Tests 2>&1 | tail -5`
Expected: `Failed: 0`. Write down the totals for the summary.

- [ ] **Step 2: Run the demo.** Use the `run` skill, or `dotnet run --project samples/DemoDocuments.Server`. With the API, create two documents in "Project Alpha" and start their workflows. The demo's README or `Program.cs` endpoints show the requests; the create endpoint now defaults `GroupId` to the first group. Reassign one entry task to `user-lead-c100`, and make the other unclaimed in `C200` (reassign it with an empty actor and org unit `C200`).

- [ ] **Step 3: Check by eye, as `user-worker-c200`** (in Project Alpha and Project Beta). Use the browser tools if available, and take screenshots:
  - The **Mine** tab is unchanged from before. It still shows the unclaimed C200 task.
  - **My groups** lists "Project Alpha" and "Project Beta" in name order. Project Beta shows "0 open · Nothing open."
  - Project Alpha shows both tasks. The chips read `Unclaimed 1`, `Alex Section Lead (Electrical) 1`. Clicking a chip filters, and clicking it again clears.
  - **Take it** on the unclaimed row: it moves to "You", the Mine tab refreshes, and the counts update.
  - **Reassign** opens the dialog. Saving moves the task.
  - As `user-unassigned`, the tab shows "You aren't in any groups."

- [ ] **Step 4:** If anything differs, fix it in the task it belongs to (with a test where the logic allows), rerun Step 1, and commit.

---

### Task 10: Version, docs, release notes

**Files:**
- Modify: `Directory.Build.props:19`
- Modify: `README.md` (the "Upgrading" note near line 76)
- Modify: `docs/architecture.md`, `docs/design.md`

- [ ] **Step 1: Bump the version.** In `Directory.Build.props`, change `<VersionSuffix>preview.16</VersionSuffix>` to `<VersionSuffix>preview.17</VersionSuffix>`.

- [ ] **Step 2: Add the release note to `README.md`**, after the preview.16 upgrading sentence:

```markdown
`0.1.0-preview.17` adds the group workload view (`WorkflowWorkload`). It needs no migration.
To use it, a host implements `IWorkflowActorResolver.GetScopesForAsync` and sets
`SubjectDescriptor.ScopeKey`. Both default to "no scope", so the view stays empty until the host
does. A host that implements `IWorkflowInboxClient` itself must add `GetWorkloadAsync`.
```

- [ ] **Step 3: Document the seams.** In `docs/architecture.md`, find where `IWorkflowActorResolver`, `IWorkflowSubjectResolver` and `IWorkflowInboxClient` are described (`grep -n "IWorkflowInboxClient\|GetOrgUnitsForAsync" docs/architecture.md`). Next to each, add one sentence on its new member, matching that section's format:
  - `GetScopesForAsync`: the scopes whose subjects an actor may see. Defaults to none.
  - `SubjectDescriptor.ScopeKey`: which scope a subject is in.
  - `GetWorkloadAsync` / `GET /inbox/workload`: open tasks in the actor's scopes, fails closed.
  - `IWorkflowEngine.GetOpenTasksAsync`: every open task, sharing the inbox predicate.

  In `docs/design.md`, add a section titled `## The workload view`:

```markdown
## The workload view

The inbox answers "what is waiting on me". The workload view answers "what is going on in the
work I share": every open task on a subject in a scope the viewer can see, whoever holds it.

A **scope** is the host's grouping of subjects (a permission group, a department). It is not an
org unit: an org unit is where a task is routed, while a scope is what a subject belongs to. The
engine knows neither. The host's directory says which scopes a person may see, and its subject
resolver says which scope each subject is in.

**It fails closed, where the inbox degrades.** An inbox row under a raw subject key is visibly
wrong, so the inbox shows it. Here the scope is the filter: without it the choices are showing
rows the viewer may not be allowed to see, or showing none and implying there is no work. So a
resolver or directory failure is an error, and a subject with no scope is left out.

**Actions reuse reassignment.** Claiming is reassigning to yourself and keeping the org unit,
so the host's `ReassignTask` policy governs both. No new operation, no new rule.

**Scale.** The client reads every open task and filters after resolving subjects. That suits
hundreds to low thousands of open tasks. If that ever stops being true, store the scope key on
the run at start, index it, and filter in SQL. The seams do not change, but the stored value then
has to be kept in step when a subject moves scope, which is why it is not done now.
```

- [ ] **Step 4: Check the build and that the docs build references are intact.**

Run: `dotnet build -c Release 2>&1 | tail -3`
Expected: `0 Warning(s)`, `0 Error(s)`. The repo keeps a zero-warning build.

- [ ] **Step 5: Commit.**

```bash
git add Directory.Build.props README.md docs/architecture.md docs/design.md
# leak gate (see Conventions); commit only if clean
git commit -m "Group workload view; 0.1.0-preview.17

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
```

Don't push or publish packages. The user does that once they have reviewed the work.

---

## Addendum (2026-12-16, after the Task 9 browser check)

The browser check found two things this plan did not cover.

1. **Claiming was a reassignment.** "Take it" called `ReassignAsync`, which hosts typically restrict to
   managers. Ordinary employees, the people the button is for, were refused. The policy also cannot
   tell a self-claim from handing work to someone else, because the authorization context does not
   carry the target. Decision: add a separate **ClaimTask** operation (Task 7b).
2. **The inbox's section picker kept the previous actor's units** after `ActorId` changed, because
   `_units` is loaded once and never reset. Real hosts never change the signed-in user mid-page, but
   the demo's "Acting as" picker does, so Mine showed "Nothing is waiting on you" for the wrong
   sections (Task 8b).

### Task 7b: ClaimTask operation

**Files:** `src/TaskRouter.Core/Abstractions/Authorization.cs`,
`src/TaskRouter.EntityFrameworkCore/IWorkflowEngine.cs`,
`src/TaskRouter.EntityFrameworkCore/WorkflowEngine.Queries.cs` (next to `ReassignTaskAsync`),
`src/TaskRouter.Core/Runner/IWorkflowRunnerClient.cs`,
`src/TaskRouter.EntityFrameworkCore/Runner/EfWorkflowRunnerClient.cs`,
`src/TaskRouter.Blazor/Http/HttpWorkflowRunnerClient.cs`, `src/TaskRouter.AspNetCore/RunnerEndpoints.cs`,
`samples/DemoDocuments.Server/Workflow/DemoAuthorizationPolicy.cs`,
`src/TaskRouter.Blazor/WorkflowWorkload.razor`, plus tests.

- **The operation.** Append `ClaimTask` to `WorkflowOperation`, at the end, because the values are
  persisted. Document it as taking an unclaimed task for yourself. It is separate from `ReassignTask`
  for the same reason `PreAssignTask` is: a host wants a different rule. Claiming is doing your own
  work; reassigning is directing someone else's.
- **The engine.** Add `IWorkflowEngine.ClaimTaskAsync(int taskId, string actorId, CancellationToken ct
  = default)`, returning `Result<Unit>`. Inside `InTransactionAsync`:
  1. Load the task and authorize `ClaimTask`.
  2. Require the task to be open (NotStarted or InProgress) and **unclaimed**
     (`AssignedToActorId == null`). Otherwise fail with "already claimed by someone else" or
     "not open".
  3. Set `AssignedToActorId = actorId` and **keep `AssignedBranchKey`**.
  4. Log "Claimed".
  5. Fire `TaskAssigned`, as reassign does.
- **Two claims at once must not both succeed.** Make the write conditional, for example
  `ExecuteUpdateAsync` with `WHERE Id = @id AND AssignedToActorId IS NULL AND Status IN (open)`, and
  treat 0 rows as "already claimed". Reload or refresh the tracked entity before firing events. Test
  it: two claims on one task from two DbContexts, run concurrently, give exactly one success.
- **The runner client.** Add `IWorkflowRunnerClient.ClaimAsync(int taskId, string actorId,
  CancellationToken ct = default)`, returning `RunnerResult`. Give it a **default interface
  implementation** returning `RunnerResult.Failed("Claiming is not supported by this client.")`, so
  host-written clients keep compiling. Implement it in the EF client and the HTTP client, and add a
  runner endpoint that takes the actor from the accessor, like the other runner writes.
- **Authorization defaults.** Check what `AllowAllAuthorizationPolicy` and any test policy do with an
  unknown operation, and keep that behaviour consistent. In the demo policy, map `ClaimTask` to
  `DoingAsync`, which already allows "anyone in the section when nobody has claimed it".
- **The component.** `WorkflowWorkload.TakeAsync` calls `Runner.ClaimAsync(item.TaskId, performer)`.
  Update the component's header comment: Take it is governed by `ClaimTask`, and Reassign by
  `ReassignTask`.
- **Tests.**
  - Claiming an unclaimed task assigns it to the caller and keeps its branch.
  - Claiming a held task fails.
  - Claiming a completed task fails.
  - Concurrent claims produce exactly one winner.
  - A policy that denies `ClaimTask` is respected.
  - HTTP round-trip, and the endpoint ignores a spoofed actor.
  - Demo policy: a section member may claim unclaimed work in their own section, and may not claim
    in another section.

### Task 8b: Inbox resets its units on actor change

In `WorkflowInbox.razor`, `OnParametersSetAsync` resets `_units = []` and `_selectedUnits = []`
when `ActorId` changes, before `LoadAsync`, so the picker and "mine" flags are reloaded for the
new actor. Check it by hand in the demo: switch "Acting as" from a C100 person to a C200 person,
and the Sections picker and rows must follow.
