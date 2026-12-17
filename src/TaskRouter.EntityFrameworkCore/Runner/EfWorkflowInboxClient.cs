using Microsoft.Extensions.Logging;

using TaskRouter.Core.Abstractions;
using TaskRouter.Core.Inbox;
using TaskRouter.Core.Model;

namespace TaskRouter.EntityFrameworkCore.Runner;

/// <summary>
/// The in-process half of the inbox.
///
/// <para>Three things it does that the engine will not, all for the same reason — the
/// engine's subject is deliberately opaque:</para>
///
/// <list type="bullet">
///   <item><b>Which org units the actor is in</b>, from
///   <see cref="IWorkflowActorResolver"/>, so the caller never has to know what an org unit
///   is.</item>
///   <item><b>What a subject is called and where it lives</b>, from
///   <see cref="IWorkflowSubjectResolver"/> — one batched call, not a join, and it needs no
///   shared DbContext. A host whose documents live in another database, or behind an HTTP
///   call, implements that seam the same way.</item>
///   <item><b>Which scopes the actor may see and which scope each subject is in</b>, for the
///   workload view, which fails closed where the inbox degrades.</item>
/// </list>
///
/// <para><b>This class does not degrade the way the runner does, and that is the point of
/// it being separate.</b> An empty inbox renders as "Nothing is waiting on you", so
/// swallowing a failed engine read would tell the user the exact opposite of the truth. The
/// engine call is unwrapped and allowed to throw. Subject resolution around it still fails
/// soft, because an unlabelled row is visibly degraded rather than false.</para>
/// </summary>
public sealed class EfWorkflowInboxClient(
    IWorkflowEngine engine,
    IWorkflowActorResolver actors,
    IWorkflowSubjectResolver subjects,
    ILogger<EfWorkflowInboxClient> logger) : IWorkflowInboxClient
{
    // One scoped instance serves every inbox component on a Blazor Server circuit, all over
    // one DbContext, and a DbContext permits one operation at a time. Two components loading
    // together (the inbox and the workload view, say) would otherwise throw "a second
    // operation was started on this context instance". Calls queue here instead.
    //
    // This does not protect against other services using the same DbContext concurrently;
    // that is the host's concern, and the standard fix is a DbContext per operation.
    //
    // Deliberately not disposed: the class is not IDisposable, and a SemaphoreSlim holds no
    // unmanaged resource unless AvailableWaitHandle is used, which it never is here.
    //
    // Only the public methods take the lock, and the Core methods and helpers they call never
    // call a public method, so it is never entered twice.
    private readonly SemaphoreSlim _serial = new(1, 1);

    /// <summary>
    /// The org units an inbox may be pointed at, flagged with the actor's own.
    /// </summary>
    public async Task<IReadOnlyList<InboxOrgUnit>> GetOrgUnitsAsync(
        string actorId, CancellationToken ct = default)
    {
        await _serial.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await GetOrgUnitsCoreAsync(actorId, ct).ConfigureAwait(false);
        }
        finally
        {
            _serial.Release();
        }
    }

    private async Task<IReadOnlyList<InboxOrgUnit>> GetOrgUnitsCoreAsync(
        string actorId, CancellationToken ct)
    {
        var mine = await actors.GetOrgUnitsForAsync(actorId, ct).ConfigureAwait(false);
        var all = await actors.GetBranchOptionsAsync(ct).ConfigureAwait(false);

        return
        [
            .. all.Select(option => new InboxOrgUnit(
                option.Key,
                option.DisplayName,
                mine.Contains(option.Key, StringComparer.Ordinal))),
        ];
    }

    public async Task<IReadOnlyList<InboxItem>> GetInboxAsync(
        string actorId, IReadOnlyList<string>? orgUnits = null, CancellationToken ct = default)
    {
        await _serial.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await GetInboxCoreAsync(actorId, orgUnits, ct).ConfigureAwait(false);
        }
        finally
        {
            _serial.Release();
        }
    }

    private async Task<IReadOnlyList<InboxItem>> GetInboxCoreAsync(
        string actorId, IReadOnlyList<string>? orgUnits, CancellationToken ct)
    {
        // Nothing asked for means the actor's own -- every unit they cover, not just one.
        // The first real host has a many-to-many person/section table and treats one person
        // as covering several sections, so asking for a single assignment here hid half of
        // their inbox with nothing to indicate it had.
        //
        // Units that were asked for are checked against the directory first. Honouring an
        // arbitrary key would let a caller enumerate unclaimed work by guessing, which is
        // why the endpoints refused to take keys at all until somebody needed to cover for
        // another section. The directory is the host's own list of what may be looked at.
        var units = orgUnits is null
            ? await actors.GetOrgUnitsForAsync(actorId, ct).ConfigureAwait(false)
            : await KnownUnitsAsync(orgUnits, ct).ConfigureAwait(false);

        // Unwrap, deliberately, where DemoRunnerClient's eleven calls all degrade instead.
        // A failure here must not be swallowed: an empty inbox renders as "Nothing is
        // waiting on you", so returning [] on a broken query tells the user the opposite
        // of the truth. Throwing surfaces it in the component's error alert.
        var rows = (await engine.GetOpenTasksForActorAsync(actorId, units, ct).ConfigureAwait(false))
            .Unwrap();

        if (rows.Count == 0)
        {
            return [];
        }

        // One batched call for every subject mentioned, rather than one per row. The host
        // decides how to answer -- a query, a cache, an HTTP call -- and the engine only
        // requires that it answer for many at once.
        var distinct = rows
            .Select(r => r.Subject)
            .Distinct()
            .ToList();

        var branchLabels = await BranchLabelsAsync(
            rows.Any(r => r.AssignedBranchKey is not null), ct).ConfigureAwait(false);

        IReadOnlyDictionary<WorkflowSubject, SubjectDescriptor> described;

        try
        {
            described = await subjects.ResolveAsync(distinct, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Fails soft, unlike the engine read above. Every row falls back to its raw
            // key and renders unclickable, which is visibly degraded rather than false --
            // and an inbox that shows the work with poor labels beats one that shows
            // nothing because a document lookup failed.
            logger.LogError(
                ex, "The subject resolver failed; inbox rows will show raw subject keys.");

            described = new Dictionary<WorkflowSubject, SubjectDescriptor>();
        }

        return
        [
            .. rows.Select(r =>
            {
                described.TryGetValue(r.Subject, out var found);

                return new InboxItem(
                    TaskId: r.TaskId,
                    TaskLabel: r.Label,
                    WorkflowName: r.WorkflowName,
                    // A subject the host could not describe keeps its row, labelled with
                    // the raw key and nothing to click. An orphaned task is a defect worth
                    // seeing, not worth hiding.
                    SubjectLabel: found?.Label ?? r.Subject.ToString(),
                    SubjectSubtitle: found?.Subtitle,
                    SubjectUrl: found?.Url ?? string.Empty,
                    BranchKey: r.AssignedBranchKey,
                    IsUnclaimed: r.IsUnclaimed,
                    IsBlocked: r.IsBlocked,
                    Created: r.Created,
                    DueDate: r.DueDate,
                    OverdueFiredAt: r.OverdueFiredAt,
                    BranchLabel: r.AssignedBranchKey is { } key
                                 && branchLabels.TryGetValue(key, out var label)
                        ? label
                        : null);
            })
        ];
    }

    public async Task<WorkloadView> GetWorkloadAsync(string actorId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);

        await _serial.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await GetWorkloadCoreAsync(actorId, ct).ConfigureAwait(false);
        }
        finally
        {
            _serial.Release();
        }
    }

    private async Task<WorkloadView> GetWorkloadCoreAsync(string actorId, CancellationToken ct)
    {

        // Not wrapped: a directory that cannot say what the viewer may see must not be read as
        // "nothing", and must never be read as "everything".
        var scopes = await actors.GetScopesForAsync(actorId, ct).ConfigureAwait(false);

        if (scopes.Count == 0)
        {
            return new WorkloadView([], []);
        }

        // A directory listing the same key twice would otherwise render that scope twice.
        // First wins, so the host's order is kept.
        scopes = [.. scopes.DistinctBy(s => s.Key, StringComparer.Ordinal)];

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

    /// <summary>
    /// What the org units are called. One call for the whole list, and only when a row
    /// actually carries a key -- a personal inbox with nothing unclaimed in it should not pay
    /// for a directory lookup. Fails soft, like the subject resolver: an unlabelled section
    /// shows its raw key, which is worse than a name and far better than no list.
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
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The directory failed; org units will show raw keys.");
        }

        return labels;
    }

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
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The directory failed; workload holders will show raw ids.");
        }

        return names;
    }

    /// <summary>
    /// The requested units the directory actually lists. An unknown key is dropped rather
    /// than refused: a stale bookmark or a renamed section should narrow an inbox, not
    /// break it.
    /// </summary>
    private async Task<IReadOnlyList<string>> KnownUnitsAsync(
        IReadOnlyList<string> requested, CancellationToken ct)
    {
        if (requested.Count == 0)
        {
            return [];
        }

        var known = (await actors.GetBranchOptionsAsync(ct).ConfigureAwait(false))
            .Select(option => option.Key)
            .ToHashSet(StringComparer.Ordinal);

        return [.. requested.Where(known.Contains)];
    }
}
