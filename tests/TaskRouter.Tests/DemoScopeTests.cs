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
