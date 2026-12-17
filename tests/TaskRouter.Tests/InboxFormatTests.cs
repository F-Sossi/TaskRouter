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
