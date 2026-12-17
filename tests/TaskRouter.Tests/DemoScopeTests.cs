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

        var scopes = await directory.GetScopesForAsync("user-worker-c200");

        CollectionAssert.AreEqual(
            new[] { "CVN-74 Availability", "DDG-51 Overhaul" },
            scopes.Select(s => s.DisplayName).ToArray());
        Assert.IsEmpty(await directory.GetScopesForAsync("user-unassigned"));
    }

    [TestMethod]
    public async Task Scopes_are_named_and_ordered_by_name()
    {
        var scopes = await new DemoDirectory(_host.Db).GetScopesForAsync("user-division-head");
        var names = new[] { "CVN-74 Availability", "DDG-51 Overhaul", "Shore Facilities" };

        CollectionAssert.AreEqual(names, scopes.Select(s => s.DisplayName).ToArray());

        var ids = await _host.Db.Groups.ToDictionaryAsync(g => g.Name, g => g.Id);
        CollectionAssert.AreEqual(
            names.Select(n => ids[n].ToString(CultureInfo.InvariantCulture)).ToArray(),
            scopes.Select(s => s.Key).ToArray());
    }

    [TestMethod]
    public async Task Groups_are_seeded_into_a_database_seeded_before_memberships_existed()
    {
        var removable = await _host.Db.Groups
            .Where(g => g.Name == "DDG-51 Overhaul" || g.Name == "Shore Facilities")
            .ToListAsync();
        var groupsBefore = await _host.Db.Groups.CountAsync();
        var membershipsBefore = await _host.Db.PersonGroups.CountAsync();

        _host.Db.PersonGroups.RemoveRange(await _host.Db.PersonGroups.ToListAsync());
        await _host.Db.SaveChangesAsync();
        _host.Db.Groups.RemoveRange(removable);
        await _host.Db.SaveChangesAsync();

        await DemoWorkflowSeeder.SeedAsync(_host.Db);

        Assert.AreEqual(membershipsBefore, await _host.Db.PersonGroups.CountAsync());
        Assert.AreEqual(groupsBefore, await _host.Db.Groups.CountAsync());
        Assert.IsTrue(await _host.Db.Groups.AnyAsync(g => g.Name == "DDG-51 Overhaul"));
        Assert.IsTrue(await _host.Db.Groups.AnyAsync(g => g.Name == "Shore Facilities"));
    }

    [TestMethod]
    public async Task Seeding_twice_changes_nothing()
    {
        var groups = await _host.Db.Groups.CountAsync();
        var memberships = await _host.Db.PersonGroups.CountAsync();

        await DemoWorkflowSeeder.SeedAsync(_host.Db);

        Assert.AreEqual(groups, await _host.Db.Groups.CountAsync());
        Assert.AreEqual(memberships, await _host.Db.PersonGroups.CountAsync());
    }

    [TestMethod]
    public async Task A_document_with_no_group_has_no_scope()
    {
        var doc = new ChangeRequest
        {
            Title = "Ungrouped", DocNumber = "CR-NOGROUP", Originator = "user-originator",
            CreatorId = "user-originator"
        };
        _host.Db.Documents.Add(doc);
        await _host.Db.SaveChangesAsync();

        var subject = new WorkflowSubject("ChangeRequest", doc.Id.ToString(CultureInfo.InvariantCulture));
        var described = await new DemoSubjectResolver(_host.Db).ResolveAsync([subject]);

        Assert.IsNull(described[subject].ScopeKey);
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
