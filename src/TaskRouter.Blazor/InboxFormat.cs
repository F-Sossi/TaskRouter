namespace TaskRouter.Blazor;

/// <summary>
/// How long a task has waited and when it is due, worded identically in the inbox and the
/// workload view so the two tabs read the same. Every input is UTC and is compared against a
/// UTC <c>now</c>; <c>DateTime.Now</c> compiles and is wrong by the host's offset.
/// </summary>
internal static class InboxFormat
{
    /// <summary>How long this has been waiting. Created is UTC, so the comparison must
    /// be against UtcNow — DateTime.Now compiles and is wrong by the host's offset.</summary>
    public static string Waited(DateTime created) => Waited(created, DateTime.UtcNow);

    /// <summary>How long this has been waiting as of <paramref name="now"/>. Both values are
    /// UTC; the overload without <paramref name="now"/> supplies the clock.</summary>
    public static string Waited(DateTime created, DateTime now)
    {
        var age = now - created;

        return age.TotalDays >= 1 ? $"{(int)age.TotalDays}d"
            : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h"
            : $"{Math.Max(1, (int)age.TotalMinutes)}m";
    }

    /// <summary>
    /// The Due cell's text: how long until due or how long overdue, and whether an
    /// escalation was raised.
    ///
    /// One helper rather than a suffix appended in markup, because the two values can
    /// disagree and only something seeing both can decide what to say.
    /// <c>OverdueFiredAt</c> is a one-way stamp while the sweep keeps repairing
    /// <c>DueDate</c> underneath it — a deadline extended after an escalation fired
    /// leaves a task no longer late but already chased, and a deadline removed entirely
    /// leaves one with no date at all. Rendering the marker only inside the has-a-date
    /// branch lost it in that second case.
    ///
    /// The marker is deliberately independent of whether the task is currently late: it
    /// is history, not status. Once somebody has been told, that stays true, and a
    /// triage list needs to know it whatever the date has since done.
    /// </summary>
    public static string DueCell(DateTime? due, DateTime? escalatedAt) =>
        DueCell(due, escalatedAt, DateTime.UtcNow);

    /// <summary>
    /// The Due cell's text as of <paramref name="now"/>. See the overload without
    /// <paramref name="now"/> for why the marker is history, not status.
    /// </summary>
    public static string DueCell(DateTime? due, DateTime? escalatedAt, DateTime now)
    {
        var escalated = escalatedAt is not null;

        if (due is not { } d)
        {
            return escalated ? "escalated" : "—";
        }

        return escalated ? $"{DueIn(d, now)} · escalated" : DueIn(d, now);
    }

    /// <summary>
    /// How long until this is due, or how long it has been overdue. DueDate is UTC, so
    /// the comparison must be against UtcNow — DateTime.Now compiles and is wrong by the
    /// host's offset. Same arithmetic as <see cref="Waited(DateTime, DateTime)"/>, opposite sign.
    /// </summary>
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
