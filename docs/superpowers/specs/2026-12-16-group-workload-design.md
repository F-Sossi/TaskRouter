# Group workload view — design

**Date:** 2026-12-16
**Release:** 0.1.0-preview.17
**Status:** approved design, pending implementation plan

## Problem

The inbox (`WorkflowInbox`) answers "what is waiting on me": tasks assigned to the viewer by
name, plus unclaimed tasks in the org units the viewer covers. It cannot answer "what is going
on in the work I share with other people": who holds which task on the documents my groups
own, and what nobody has picked up.

Hosts commonly scope their subjects to permission groups. A person belongs to several groups
and every subject is in exactly one. The engine knows nothing about those groups. It stores an
opaque subject and, per task, an assignee and an optional org-unit key.

## Goal

A second view beside the inbox, **"My groups"**: every open task on every subject in a scope
the viewer can see, organized by scope. It shows unclaimed work and who holds what. From the
view, people can claim unclaimed work and reassign tasks.

## Vocabulary

**Scope** is the library's word for the host's grouping of subjects: a permission group,
department, programme, or anything else. A scope has an opaque `Key` and a `DisplayName`. A
subject is in at most one scope. Which scopes a person can see is the host's decision.

A scope is not an org unit (branch key). An org unit is where a *task* is routed. A scope is
what a *subject* belongs to. The two are independent, and the view shows both.

## 1. Seams and data flow

### Directory: which scopes a person can see

A new member on `IWorkflowActorResolver`, with a default implementation so that existing hosts
keep compiling:

```csharp
Task<IReadOnlyList<ScopeOption>> GetScopesForAsync(string actorId, CancellationToken ct = default)
    => Task.FromResult<IReadOnlyList<ScopeOption>>([]);

public sealed record ScopeOption(string Key, string DisplayName);   // TaskRouter.Core.Abstractions
```

The host answers with exactly the scopes whose subjects the person may open. The library
applies no hierarchy or rule of its own: inheritance, admin-sees-everything and similar rules
belong to the host. The default answer, no scopes, makes the tab say the person is in no
groups.

`NullDirectory` keeps the default.

### Subject resolver: which scope a subject is in

`SubjectDescriptor` gets a field appended with a default, because hosts construct it
positionally:

```csharp
public sealed record SubjectDescriptor(string? Label, string? Subtitle, string? Url, string? ScopeKey = null);
```

The existing batched `IWorkflowSubjectResolver.ResolveAsync` fills it. No new resolver call is
needed.

### Engine: every open task

A new read on `IWorkflowEngine` / `WorkflowEngine` (in `WorkflowEngine.Inbox.cs`):

```csharp
Task<Result<IReadOnlyList<InboxTaskSnapshot>>> GetOpenTasksAsync(CancellationToken ct = default);
```

The predicate matches `GetOpenTasksForActorAsync` minus the assignee clause:

- status is `NotStarted` or `InProgress` (a positive list, which excludes `Forked`)
- not archived, and not in a test run
- ordered by `(Created, Id)`
- the same second query sets `IsBlocked`

The two methods share one private query builder, so the predicate cannot drift between them.
`IsUnclaimed` keeps its meaning (`AssignedToActorId == null`).

### Inbox client: the workload

A new member on `IWorkflowInboxClient`:

```csharp
Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default);

public sealed record WorkloadView(IReadOnlyList<ScopeOption> Scopes, IReadOnlyList<WorkloadItem> Items);
```

`WorkloadItem` carries the fields of `InboxItem` plus:

- `ScopeKey`
- `AssignedToActorId`, `AssigneeName`

`BranchKey` and `BranchLabel` keep their `InboxItem` names and meaning.

It is a separate record rather than more fields on `InboxItem`, because the two views now
answer different questions.

`EfWorkflowInboxClient.GetWorkloadAsync` runs in this order:

1. `actors.GetScopesForAsync(actorId)`. If there are no scopes, return
   `WorkloadView([], [])` without calling the engine.
2. `engine.GetOpenTasksAsync()`, unwrapped. A failure throws, as the inbox read does.
3. `subjects.ResolveAsync(distinct subjects)`, in one batch.
4. Keep only rows whose descriptor's `ScopeKey` is in the scope set (ordinal comparison).
5. Resolve the remaining rows' assignee names and branch labels in one batch each.
6. Return the scopes in the host's order, with the rows in engine order.

`HttpWorkflowInboxClient.GetWorkloadAsync` calls `GET {base}/inbox/workload`. The endpoint, in
`InboxEndpoints.cs`, takes the actor from `IWorkflowEndpointActorAccessor`, the same way
`/inbox/items` does.

### Failure rules: deliberately stricter than the inbox

Scopes are usually permissions, so this view **fails closed**:

| Situation | Behaviour | Why |
|---|---|---|
| Subject resolver throws | The call throws, and the tab shows an error | The inbox degrades to raw keys, but here an unresolved scope cannot be filtered on. Showing rows would leak them, and showing nothing would claim there is no work. |
| Descriptor missing, or `ScopeKey` null | The row is left out | Nothing says the viewer may see it. It still appears in the inbox if it is theirs. |
| Directory throws on scopes | The call throws | As above. |
| Assignee name or branch label lookup fails | Fails soft: raw id shown | A label is cosmetic. |
| Caller supplies a different actor to the endpoint | Ignored; the authenticated actor is used | Nobody may read another person's groups. |

### Scale

Step 2 reads every open task in the system on each load. That suits deployments with hundreds
to low thousands of open tasks. The upgrade path, if it is ever needed, is to store a
`ScopeKey` on `WorkflowRun` at start, index it, and filter in SQL. The client-facing seams above
(`GetWorkloadAsync`, the directory and the resolver) would not change, but filtering in SQL needs
a filtered read on `IWorkflowEngine`: a new member, and so breaking for anyone implementing the
engine themselves. It is not built now because it needs a
migration and a way to keep the stored value in sync when a subject moves scope.

## 2. UI

### `WorkflowWorkload` component (TaskRouter.Blazor)

A new component beside `WorkflowInbox`, which is unchanged. The host page composes the two as
tabs, so either can be used alone.

**Parameters**

- `ActorId` (required)
- `OnCountChanged` (`EventCallback<int>`): the open-row count after each load
- `OnChanged` (`EventCallback`): raised after a successful claim or reassign, so the host can
  refresh the inbox tab
- `AllowActions` (`bool`, default `true`): `false` draws no action column
- public `RefreshAsync()`

**Layout:** one `MudExpansionPanel` per scope, in the host's order.

- **Header:** the scope name, then `N open · N unclaimed · N overdue`. Scopes with nothing open
  are still listed, showing "0 open", so "nothing to do" reads differently from "missing".
- **Summary chips:** one for `Unclaimed` and one per assignee, with counts, sorted by count
  (`Unclaimed` first). The viewer's own chip reads "You". Clicking a chip filters that scope's
  table to it, and clicking again clears the filter.
- **Table** (`MudTable`, sortable):
  - **Task:** a link to the subject, the Blocked chip, and the workflow name as a caption
  - **Document:** label and subtitle
  - **Assignee:** the name, or "Unclaimed · \<org unit label\>"
  - **Waiting** and **Due**
  - **Actions**

  The default sort is `(Created, TaskId)` ascending. The Waiting and Due wording, the escalation
  marker and the link handling (`AppRelativeUrl`) are shared with `WorkflowInbox`. They move into
  one internal helper so the two tabs read the same.

**Actions.** Both use the existing `IWorkflowRunnerClient.ReassignAsync`, which means the host's
`WorkflowOperation.ReassignTask` policy decides who may act. No new write path or operation is
added.

- **Take it:** unclaimed rows only, one click, no dialog. Calls
  `ReassignAsync(taskId, toActorId: viewer, toBranchKey: row's current branch key, ...)`, so the
  task keeps its org unit.
- **Reassign:** every row. Opens the existing `RunnerReassignDialog`, populated from
  `IWorkflowRunnerClient.GetActorsAsync` / `GetOrgUnitsAsync`.
- **On success:** reload the view, then raise `OnChanged`.
- **On refusal:** the engine's message appears in a dismissible error alert above the panels,
  as in the runner. Buttons are not hidden in advance, because no "may I?" query exists, which
  is the runner's existing behaviour.
- Buttons are disabled while an action is in flight. Loads are serialized with a semaphore, as
  `WorkflowInbox` does.

**Empty and error states**

- No scopes: "You aren't in any groups."
- Load failure: an error alert. Never an empty list.

### Host page

The host's "My tasks" page shows `[ Mine (n) ] [ My groups (n) ]` using `MudTabs`. Each
component feeds its badge through `OnCountChanged`. The workload's `OnChanged` calls the inbox's
`RefreshAsync`.

## 3. Demo host, tests, release

### Demo (`samples/DemoDocuments.Server`)

- Documents already have `GroupId`. Add a `PersonGroup` join (`ActorId`, `GroupId`), a
  migration, and seed data that puts at least one person in two groups and leaves one group
  with no open work.
- `DemoSubjectResolver` sets `ScopeKey = GroupId`.
- The demo directory implements `GetScopesForAsync` from `PersonGroup`.
- `Inbox.razor` gets the tabs, with "Acting as" driving both.

### Tests (MSTest, existing fixtures)

- **Engine:** `GetOpenTasksAsync` returns open tasks whatever the assignee. It excludes Forked,
  Completed, Cancelled, archived tasks and test runs. It sets `IsBlocked` and orders by
  `(Created, Id)`, matching `GetOpenTasksForActorAsync` on a shared fixture.
- **EF client:**
  - filters by scope
  - with no scopes, returns empty without an engine call
  - leaves out rows with a null or missing scope
  - throws when the resolver throws, and when the directory throws
  - one person in two scopes gets both
  - resolves assignee names, and shows the raw id when the name lookup fails
- **Endpoint:** `/inbox/workload` uses the authenticated actor and ignores a spoofed actor.
- **HTTP client:** round-trips `WorkloadView`.
- **Defaults:** a directory that does not override `GetScopesForAsync` yields an empty view, and
  a positional `SubjectDescriptor` still constructs.
- **Component:** covered through a bUnit test if the suite already has that harness (to check
  during planning). Otherwise by the client tests plus a manual pass in the demo.

### Release

- Version `0.1.0-preview.17`.
- `docs/architecture.md`: the new seam members and the workload read.
- `docs/design.md`: the view, why it fails closed, and the stored-scope upgrade path.
- No migration in the library. The demo's migration is its own.
- Compatibility: new interface members have default implementations. On `IWorkflowInboxClient`,
  a host that implements the seam itself must add `GetWorkloadAsync`; this is called out in the
  release notes. The new record field is appended with a default.

## Out of scope

- totals or charts across scopes
- saved filters
- paging
- live push updates
- a per-row "may I?" permission query
- storing scope on the run (see Scale)
