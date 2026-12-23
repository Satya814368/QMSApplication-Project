using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Data;
using QMSApplication.Models;
using QMSApplication.Pages;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class DepartmentAndTimerTests
{

    [Theory]
    [InlineData(-7, "Submitted", true)]
    [InlineData(-1, "Submitted", true)]
    [InlineData(-8, "Submitted", false)]
    [InlineData(0, "Submitted", false)]
    [InlineData(-1, "Approved", false)]
    [InlineData(-1, "Rejected", false)]
    [InlineData(-1, "Draft", false)]
    public async Task PreviousWeekLock(int offset, string status, bool expected)
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var worker = User("worker");
        db.PortalUsers.Add(worker);
        await db.SaveChangesAsync();
        var date = new TimesheetsModel(db).Monday.AddDays(offset).AddHours(-5.5);
        db.TimeEntries.Add(new TimeEntry { UserId = worker.Id, StartUtc = date, EndUtc = date,
            Status = status, WorkMinutes = 30, Category = "Work review", CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var page = await Timesheets(db, worker);
        Assert.Equal(expected, page.Locked);
    }

    [Fact]
    public async Task DepartmentDeletionRequiresAdminAndConfirmationAndPreservesTeamsAndWork()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var department = new Department { Name = "Example", NormalizedName = "EXAMPLE" };
        manager.Department = department;
        manager.ManagerDepartmentScope = true;
        var worker = User("inactive");
        worker.IsActive = false;
        worker.Department = department;
        var team = new Team { Name = "Test", NormalizedName = "TEST", Department = department };
        db.AddRange(admin, worker, new TeamManager { Team = team, User = manager },
            new MDEntity { RecordID = "HIST-1", DepartmentName = department.Name, Team = team });
        await db.SaveChangesAsync();
        var stamp = manager.SecurityStamp;
        var accounts = new AccountService(db);

        Assert.Contains("2 user", (await accounts.DeleteDepartment(admin.Username, department.Id, department.Name, "Cleanup"))!);
        Assert.NotNull(await accounts.DeleteDepartment(manager.Username, department.Id, department.Name, "Cleanup", true));
        Assert.NotNull(await accounts.DeleteDepartment(admin.Username, department.Id, "wrong", "Cleanup", true));
        Assert.Null(await accounts.DeleteDepartment(admin.Username, department.Id, department.Name, "Cleanup", true));
        db.ChangeTracker.Clear();

        Assert.Empty(await db.Departments.ToListAsync());
        Assert.Null((await db.Teams.SingleAsync()).DepartmentId);
        Assert.Null((await db.PortalUsers.SingleAsync(u => u.Id == worker.Id)).DepartmentId);
        var updatedManager = await db.PortalUsers.SingleAsync(u => u.Id == manager.Id);
        Assert.Null(updatedManager.DepartmentId);
        Assert.False(updatedManager.ManagerDepartmentScope);
        Assert.NotEqual(stamp, updatedManager.SecurityStamp);
        Assert.Equal(team.Id, (await db.TeamManagers.SingleAsync()).TeamId);
        var record = await db.MDRecords.SingleAsync();
        Assert.Equal(team.Id, record.TeamId);
        Assert.Equal("Example", record.DepartmentName);
        Assert.Equal("Department deleted", (await db.TeamAuditEvents.SingleAsync()).Action);
    }

    [Fact]
    public async Task AssignedManagerCanDeleteOnlyAnOwnDepartmentTeamAndLinksWithoutDeletingUsers()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var leader = User("lead", "Team Lead");
        var worker = User("worker");
        var department = new Department { Name = "Own", NormalizedName = "OWN" };
        manager.Department = department;
        manager.ManagerDepartmentScope = true;
        var own = new Team { Name = "Own team", NormalizedName = "OWN TEAM", Department = department, LeadUser = leader };
        var unassigned = new Team { Name = "Unassigned", NormalizedName = "UNASSIGNED", Department = department };
        var foreign = new Team { Name = "Foreign", NormalizedName = "FOREIGN",
            Department = new Department { Name = "Other", NormalizedName = "OTHER" } };
        db.AddRange(admin, unassigned, new TeamManager { Team = own, User = manager },
            new TeamManager { Team = foreign, User = manager }, new TeamMembership { Team = own, User = worker });
        await db.SaveChangesAsync();
        var setup = new TeamSetupService(db);

        Assert.NotNull(await setup.DeleteTeam(leader.Username, own.Id, own.Version, own.Name, "Cleanup"));
        Assert.NotNull(await setup.DeleteTeam(manager.Username, unassigned.Id, unassigned.Version, unassigned.Name, "Cleanup"));
        Assert.NotNull(await setup.DeleteTeam(manager.Username, foreign.Id, foreign.Version, foreign.Name, "Cleanup"));
        Assert.NotNull(await setup.DeleteTeam(manager.Username, own.Id, Guid.NewGuid(), own.Name, "Cleanup"));
        Assert.NotNull(await setup.DeleteTeam(manager.Username, own.Id, own.Version, "wrong", "Cleanup"));
        Assert.Null(await setup.DeleteTeam(manager.Username, own.Id, own.Version, own.Name, "Cleanup"));
        Assert.Null(await setup.DeleteTeam(admin.Username, foreign.Id, foreign.Version, foreign.Name, "Cleanup"));

        Assert.Equal(unassigned.Id, (await db.Teams.SingleAsync()).Id);
        Assert.Empty(await db.TeamMemberships.ToListAsync());
        Assert.Empty(await db.TeamManagers.ToListAsync());
        Assert.Equal(4, await db.PortalUsers.CountAsync());
        Assert.Equal(2, await db.TeamAuditEvents.CountAsync(e => e.Action == "Team deleted"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnassignMemberClearsOnlyTheMatchingDepartmentAndKeepsWork(bool hasDifferentDepartment)
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var worker = User("worker");
        var team = new Team { Name = "FSW", NormalizedName = "FSW",
            Department = new Department { Name = "FSW", NormalizedName = "FSW" } };
        worker.Department = hasDifferentDepartment
            ? new Department { Name = "Other", NormalizedName = "OTHER" }
            : team.Department;
        db.AddRange(admin, new TeamMembership { Team = team, User = worker });
        await db.SaveChangesAsync();
        var work = new MDEntity { RecordID = "FSW-1", TeamId = team.Id, AssignedTo = worker.Username };
        db.MDRecords.Add(work);
        await db.SaveChangesAsync();
        var stamp = worker.SecurityStamp;
        var version = worker.Version;
        long? expectedDepartment = hasDifferentDepartment ? worker.DepartmentId : null;

        Assert.Null(await new TeamSetupService(db).RemoveMember(admin.Username, worker.Id, team.Id, "Unassign"));
        Assert.False(await db.TeamMemberships.AnyAsync());
        var account = await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == worker.Id);
        Assert.Equal(expectedDepartment, account.DepartmentId);
        Assert.Equal(hasDifferentDepartment, account.SecurityStamp == stamp);
        Assert.Equal(hasDifferentDepartment, account.Version == version);
        var savedWork = await db.MDRecords.AsNoTracking().SingleAsync();
        Assert.Equal(work.TeamId, savedWork.TeamId);
        Assert.Equal(worker.Username, savedWork.AssignedTo);
        Assert.True(await db.TeamAuditEvents.AnyAsync(e => e.Action == "Member unassigned"));
    }

    [Fact]
    public async Task TeamDepartmentChangesSyncTheRosterAndManagerAffiliationStaysIndependent()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var member = User("member");
        var lead = User("lead", "Team Lead");
        var original = new Department { Name = "Original", NormalizedName = "ORIGINAL" };
        var destination = new Department { Name = "New", NormalizedName = "NEW" };
        var team = new Team { Name = "Team", NormalizedName = "TEAM", LeadUser = lead, Department = original };
        manager.Department = member.Department = lead.Department = original;
        db.AddRange(admin, destination, new TeamMembership { Team = team, User = member },
            new TeamManager { Team = team, User = manager });
        await db.SaveChangesAsync();
        var setup = new TeamSetupService(db);

        Assert.Null(await setup.SetDepartment(admin.Username, team.Id, destination.Id, team.Version));
        Assert.Equal(destination.Id, member.DepartmentId);
        Assert.Equal(destination.Id, lead.DepartmentId);
        Assert.Null(await setup.SetLead(admin.Username, team.Id, null, team.Version));
        Assert.Null(lead.DepartmentId);
        Assert.Equal("Team Lead", lead.Role);
        Assert.Null(await setup.DeleteTeam(admin.Username, team.Id, team.Version, team.Name, "Retire team"));
        Assert.Null((await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == member.Id)).DepartmentId);
        Assert.Equal(original.Id, (await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == manager.Id)).DepartmentId);
    }

    [Fact]
    public async Task TeamDeletionKeepsTeamsWithDeliverables()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var team = new Team { Name = "Historical", NormalizedName = "HISTORICAL" };
        db.AddRange(admin, team);
        await db.SaveChangesAsync();
        db.MDRecords.Add(new MDEntity { RecordID = "HIST-1", TeamId = team.Id });
        await db.SaveChangesAsync();

        Assert.NotNull(await new TeamSetupService(db).DeleteTeam(admin.Username, team.Id, team.Version, team.Name, "Cleanup"));
        Assert.Single(await db.Teams.ToListAsync());
        Assert.Equal(1, await db.MDRecords.CountAsync());
        Assert.Empty(await db.TeamAuditEvents.ToListAsync());
    }

    [Fact]
    public async Task RemovingManagerRoleRevokesScopeAndKeepsAffiliation()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var department = new Department { Name = "Example", NormalizedName = "EXAMPLE" };
        manager.Department = department;
        manager.ManagerDepartmentScope = true;
        var team = new Team { Name = "Test", NormalizedName = "TEST", Department = department };
        db.AddRange(admin, new TeamManager { Team = team, User = manager });
        await db.SaveChangesAsync();
        var stamp = manager.SecurityStamp;

        Assert.Null(await new AccountService(db).Change(admin.Username, manager.Id, manager.Version, "User",
            true, true, department.Id, true, "Role change"));
        Assert.False(manager.ManagerDepartmentScope);
        Assert.NotEqual(stamp, manager.SecurityStamp);
        Assert.Empty(await new AccessService(db).ManagedTeams(manager).ToListAsync());
        var profile = await new ProfileService(db).Load(manager);
        Assert.Equal("Example", profile.Department);
        Assert.Empty(profile.Teams);
    }

    [Fact]
    public async Task RemovingTeamManagerBlocksPeopleChangesEvenWithDepartmentWorkAccess()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var lead = User("lead", "Team Lead");
        var worker = User("worker");
        var candidate = User("candidate");
        var department = new Department { Name = "Example", NormalizedName = "EXAMPLE" };
        manager.Department = lead.Department = worker.Department = candidate.Department = department;
        manager.ManagerDepartmentScope = true;
        var team = new Team { Name = "Former team", NormalizedName = "FORMER TEAM", Department = department };
        var otherTeam = new Team { Name = "Retained team", NormalizedName = "RETAINED TEAM", Department = department };
        db.AddRange(admin, lead, candidate, new TeamManager { Team = team, User = manager },
            new TeamManager { Team = otherTeam, User = manager }, new TeamMembership { Team = team, User = worker });
        await db.SaveChangesAsync();
        var setup = new TeamSetupService(db);
        Assert.Null(await setup.SetLead(manager.Username, team.Id, lead.Id, team.Version));
        Assert.Null(await setup.SetManager(admin.Username, team.Id, manager.Id, true, team.Version));

        Assert.Contains(await setup.ManagedTeams(manager).Select(t => t.Id).ToListAsync(), id => id == team.Id);
        Assert.Equal(otherTeam.Id, Assert.Single(await setup.PeopleManagementTeams(manager).ToListAsync()).Id);
        Assert.NotNull(await setup.SetLead(manager.Username, team.Id, null, team.Version));
        Assert.NotNull(await setup.MoveMember(manager.Username, candidate.Id, team.Id, null, null));
        Assert.NotNull(await setup.MoveMember(manager.Username, worker.Id, otherTeam.Id, team.Id, "Transfer"));
        Assert.NotNull(await setup.RemoveMember(manager.Username, worker.Id, team.Id, "Removal"));

        var http = new DefaultHttpContext();
        http.Items[typeof(AccessService)] = manager;
        var page = new MyTeamModel(db, setup) { PageContext = new PageContext { HttpContext = http } };
        page.TempData = new TempDataDictionary(http, new TestNotices());
        await page.OnGetAsync();
        Assert.False(page.CanSetLeadership(team.Id));
        Assert.False(page.CanManagePeople(team.Id));
        Assert.True(page.CanSetLeadership(otherTeam.Id));

        Assert.Equal(lead.Id, (await db.Teams.SingleAsync(t => t.Id == team.Id)).LeadUserId);
        Assert.Equal(team.Id, (await db.TeamMemberships.SingleAsync()).TeamId);
        Assert.Equal("Example", (await new ProfileService(db).Load(manager)).Department);
        Assert.Null(await setup.MoveMember(manager.Username, candidate.Id, otherTeam.Id, null, null));
    }

    [Fact]
    public async Task ManagerRosterAndTeamChangesRequireAnAdminAssignedDepartment()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var manager = User("manager", "Manager");
        var noDepartmentManager = User("unassigned-manager", "Manager");
        var local = User("local");
        var remote = User("remote");
        var remoteRosterMember = User("remote-roster-member");
        var unassigned = User("unassigned");
        var lead = User("local-lead", "Team Lead");
        var unassignedLead = User("unassigned-lead", "Team Lead");
        var department = new Department { Name = "Labelling", NormalizedName = "LABELLING" };
        var other = new Department { Name = "FSW", NormalizedName = "FSW" };
        manager.Department = local.Department = lead.Department = department;
        remote.Department = remoteRosterMember.Department = other;
        var own = new Team { Name = "Local team", NormalizedName = "LOCAL TEAM", Department = department };
        var foreign = new Team { Name = "Remote team", NormalizedName = "REMOTE TEAM", Department = other };
        var unassignedForeignTeam = new Team { Name = "Other FSW team", NormalizedName = "OTHER FSW TEAM", Department = other };
        db.AddRange(local, remote, unassigned, lead, unassignedLead, unassignedForeignTeam,
            new TeamMembership { Team = foreign, User = remoteRosterMember },
            new TeamManager { Team = own, User = manager },
            new TeamManager { Team = foreign, User = manager },
            new TeamManager { Team = own, User = noDepartmentManager },
            new TeamMembership { Team = own, User = remote });
        await db.SaveChangesAsync();
        var setup = new TeamSetupService(db);
        var http = new DefaultHttpContext();
        http.Items[typeof(AccessService)] = manager;
        var page = new MyTeamModel(db, setup) { PageContext = new PageContext { HttpContext = http } };
        await page.OnGetAsync();
        Assert.Equal(new[] { "Labelling", "FSW" }, page.DepartmentAffiliations);
        Assert.Equal((await new ProfileService(db).Load(manager)).DepartmentAffiliations.ToArray(),
            page.DepartmentAffiliations.ToArray());
        Assert.Equal(new[] { own.Id, foreign.Id }.OrderBy(id => id), page.Teams.Select(t => t.Id).OrderBy(id => id));
        Assert.False(page.CanManagePeople(foreign.Id));
        Assert.Contains(page.Users, u => u.Id == local.Id);
        Assert.DoesNotContain(page.Users, u => u.Id == unassigned.Id || u.Id == remote.Id);
        Assert.Empty(page.TeamMembers[own.Id]);
        Assert.Equal(remoteRosterMember.Id, Assert.Single(page.TeamMembers[foreign.Id]).Id);
        Assert.False(page.CanMoveTo(local, null, foreign));
        Assert.Empty(await setup.VisiblePeople(noDepartmentManager).ToListAsync());

        Assert.NotNull(await setup.MoveMember(manager.Username, unassigned.Id, own.Id, null, null));
        Assert.NotNull(await setup.MoveMember(manager.Username, local.Id, foreign.Id, null, "Cross department"));
        Assert.NotNull(await setup.RemoveMember(manager.Username, remote.Id, own.Id, "Wrong department"));
        Assert.NotNull(await setup.SetLead(manager.Username, own.Id, unassignedLead.Id, own.Version));
        Assert.Null(await setup.MoveMember(manager.Username, local.Id, own.Id, null, null));
        Assert.Null(await setup.RemoveMember(manager.Username, local.Id, own.Id, "Unassign"));
        Assert.Null(await setup.SetLead(manager.Username, own.Id, lead.Id, own.Version));
        Assert.Null(await setup.SetLead(manager.Username, own.Id, null, own.Version));
        Assert.Null(await setup.MoveMember(manager.Username, local.Id, own.Id, null, null));
        Assert.Null(await setup.SetLead(manager.Username, own.Id, lead.Id, own.Version));
        Assert.Null(await setup.DeleteTeam(manager.Username, own.Id, own.Version, own.Name, "Retire"));
        Assert.Equal(department.Id, (await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == local.Id)).DepartmentId);
        Assert.Equal(department.Id, (await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == lead.Id)).DepartmentId);
        Assert.Null((await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == unassigned.Id)).DepartmentId);
        Assert.Null((await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == unassignedLead.Id)).DepartmentId);
    }

    private sealed class TestNotices : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    [Theory]
    [InlineData("User", "Work execution", true, "Manager")]
    [InlineData("Team Lead", "Session", false, "Admin")]
    [InlineData("User", "Meetings internal", false, "Manager")]
    [InlineData("Team Lead", "Project trainings", true, "Manager")]
    public async Task TimesheetReviewScope(string role, string category, bool approve, string reviewerRole)
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var employee = User("employee", role);
        var manager = User("manager", "Manager");
        var outsider = User("outside", "Manager");
        var admin = User("admin", "Admin");
        employee.Department = manager.Department = new Department { Name = "Local", NormalizedName = "LOCAL" };
        outsider.Department = new Department { Name = "Remote", NormalizedName = "REMOTE" };
        db.AddRange(employee, manager, outsider, admin);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, employee);
        await page.OnPostRecordAsync(category, "Example", page.Today, 1, 15, "Details", "Save", "10:00", "11:15");
        var entry = await db.TimeEntries.SingleAsync();
        Assert.Equal(75, entry.WorkMinutes);
        Assert.Equal("Draft", entry.Status);
        Assert.Empty((await Timesheets(db, manager)).Entries);
        await page.OnPostSubmitAsync(entry.Id);
        Assert.Equal("Submitted", entry.Status);
        await page.OnPostReviewAsync(entry.Id, true, null);
        var remote = await Timesheets(db, outsider);
        Assert.Empty(remote.Entries);
        await remote.OnPostReviewAsync(entry.Id, true, null);
        Assert.Equal("Submitted", entry.Status);
        var reviewer = reviewerRole == "Admin" ? admin : manager;
        var reviewPage = await Timesheets(db, reviewer);
        Assert.True(reviewPage.CanReviewEntry(reviewPage.Entries.Single()));
        await reviewPage.OnPostReviewAsync(entry.Id, approve, "Checked");
        await (await Timesheets(db, admin)).OnPostReviewAsync(entry.Id, !approve, "Duplicate");
        var saved = await db.TimeEntries.AsNoTracking().SingleAsync();
        Assert.Equal(approve ? "Approved" : "Rejected", saved.Status);
        Assert.Equal(reviewer.Id, saved.ReviewedById);
        Assert.Equal("Checked", saved.ReviewComment);

        var decision = saved.Status;
        await (await Timesheets(db, outsider)).OnPostReviewAsync(entry.Id, !approve, "Out of scope", decision);
        await (await Timesheets(db, reviewer)).OnPostReviewAsync(entry.Id, !approve, "", decision);
        Assert.Equal(decision, (await db.TimeEntries.AsNoTracking().SingleAsync()).Status);
        await (await Timesheets(db, reviewer)).OnPostReviewAsync(entry.Id, !approve, "Corrected after review", decision);
        Assert.Equal(approve ? "Rejected" : "Approved", (await db.TimeEntries.AsNoTracking().SingleAsync()).Status);
        Assert.Contains(await db.TimeEntryAudits.ToListAsync(), audit => audit.Action == "Change decision" &&
            audit.ActorId == reviewer.Id && audit.Details.Contains("Corrected after review"));
    }

    [Fact]
    public async Task DepartmentBatchAndPreviousWeekReview()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var manager = User("manager","Manager");
        var admin = User("admin","Admin");
        var employee = User("employee");
        var lead = User("lead","Team Lead");
        var outside = User("outside");
        var dept = new Department { Name = "Labelling", NormalizedName = "LABELLING" };
        manager.Department = lead.Department = employee.Department = dept;
        outside.Department = new Department { Name = "Other", NormalizedName = "OTHER" };
        db.AddRange(manager, admin, employee, lead, outside);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, manager);
        var day = page.Monday.AddDays(-3);
        async Task Add(TimesheetsModel model, long? department, params long[] ids)
        {
            await model.OnPostMeetingAsync(department, ids, "Session", "Review", day, "10:00", "10:30", null);
        }
        var adminPage = await Timesheets(db, admin);
        await Add(page, dept.Id, employee.Id, outside.Id);
        await Add(page, outside.DepartmentId, outside.Id);
        await Add(adminPage, null, outside.Id);
        await Add(await Timesheets(db, lead), dept.Id, employee.Id);
        Assert.Empty(await db.TimeEntries.ToListAsync());
        await Add(page, dept.Id, employee.Id, employee.Id, lead.Id);
        await Add(adminPage, outside.DepartmentId, outside.Id);
        await Add(page, dept.Id, employee.Id);
        Assert.Equal(3, await db.TimeEntries.CountAsync());
        Assert.True((await Timesheets(db, employee)).Locked);
        var queue = await Timesheets(db, manager);
        var blocked = queue.Entries.Where(queue.CanReviewEntry).Where(queue.BlocksEntry).ToList();
        Assert.Equal(2, blocked.Count);
        var item = blocked.Single(e => e.UserId == employee.Id);
        await queue.OnPostReviewAsync(item.Id, true, null);
        Assert.False((await Timesheets(db, employee)).Locked);
        Assert.True((await Timesheets(db, lead)).Locked);
    }

    [Fact]
    public async Task TransferUpdatesCurrentDepartmentAndTeamForMembersAndLeads()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var admin = User("admin", "Admin");
        var manager = User("manager", "Manager");
        var outsideManager = User("outside", "Manager");
        var worker = User("worker");
        var lead = User("lead", "Team Lead");
        var original = new Department { Name = "Original", NormalizedName = "ORIGINAL" };
        var destination = new Department { Name = "Destination", NormalizedName = "DESTINATION" };
        worker.Department = lead.Department = manager.Department = original;
        outsideManager.Department = destination;
        var a = new Team { Name = "A", NormalizedName = "A", Department = original, LeadUser = lead };
        var b = new Team { Name = "B", NormalizedName = "B", Department = destination };
        var history = new MDEntity { RecordID = "TRANSFER-1", Team = a };
        db.AddRange(admin, history, new TeamMembership { User = worker, Team = a },
            new TeamManager { User = manager, Team = a }, new TeamManager { User = manager, Team = b },
            new TeamManager { User = outsideManager, Team = b });
        await db.SaveChangesAsync();
        var setup = new TeamSetupService(db);
        Assert.NotNull(await setup.MoveMember(outsideManager.Username, worker.Id, b.Id, a.Id, "Transfer"));
        Assert.NotNull(await setup.SetLead(outsideManager.Username, b.Id, lead.Id, b.Version, "Transfer"));
        Assert.NotNull(await setup.MoveMember(manager.Username, worker.Id, b.Id, a.Id, "Transfer"));
        Assert.NotNull(await setup.SetLead(manager.Username, b.Id, lead.Id, b.Version, "Transfer"));
        Assert.Null(await setup.MoveMember(admin.Username, worker.Id, b.Id, a.Id, "Transfer"));
        Assert.Null(await setup.SetLead(admin.Username, b.Id, lead.Id, b.Version, "Transfer"));
        Assert.Null((await db.Teams.AsNoTracking().SingleAsync(t => t.Id == a.Id)).LeadUserId);
        Assert.Equal(lead.Id, (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == b.Id)).LeadUserId);
        Assert.Equal(destination.Id, (await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == lead.Id)).DepartmentId);
        Assert.Equal(destination.Id, (await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == worker.Id)).DepartmentId);
        Assert.Equal(b.Id, (await db.TeamMemberships.AsNoTracking().SingleAsync(m => m.UserId == worker.Id)).TeamId);
        Assert.Equal(a.Id, (await db.MDRecords.AsNoTracking().SingleAsync()).TeamId);

        var accounts = new AccountService(db);
        Assert.Null(await accounts.Change(admin.Username, worker.Id, worker.Version, "User", true, true, original.Id, false, "Return"));
        Assert.Null(await accounts.Change(admin.Username, lead.Id, lead.Version, "Team Lead", true, true, original.Id, false, "Return"));
        Assert.Equal(a.Id, (await db.TeamMemberships.AsNoTracking().SingleAsync(m => m.UserId == worker.Id)).TeamId);
        Assert.Equal(lead.Id, (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == a.Id)).LeadUserId);
        Assert.Null((await db.Teams.AsNoTracking().SingleAsync(t => t.Id == b.Id)).LeadUserId);
    }

    [Fact]
    public async Task OlderWeekendPendingLocksNewTimeButCurrentWeekDoesNot()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var employee = User("employee");
        var admin = User("admin", "Admin");
        db.AddRange(employee, admin);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, employee);
        var current = new TimeEntry { UserId = employee.Id, Status = "Submitted",
            StartUtc = DateTime.SpecifyKind(page.Monday, DateTimeKind.Utc),
            EndUtc = DateTime.SpecifyKind(page.Monday, DateTimeKind.Utc), WorkMinutes = 45 };
        var older = new TimeEntry { UserId = employee.Id, Status = "Submitted",
            StartUtc = DateTime.SpecifyKind(page.Monday.AddDays(-8), DateTimeKind.Utc),
            EndUtc = DateTime.SpecifyKind(page.Monday.AddDays(-8), DateTimeKind.Utc), WorkMinutes = 45 };
        db.TimeEntries.Add(current);
        await db.SaveChangesAsync();
        Assert.False((await Timesheets(db, employee)).Locked);
        db.TimeEntries.Add(older);
        await db.SaveChangesAsync();
        page = await Timesheets(db, employee);
        Assert.True(page.Locked);
        await page.OnPostRecordAsync("Work execution", "Blocked", page.Today, 1, 0, null, "Save");
        Assert.Equal(2, await db.TimeEntries.CountAsync());
        await (await Timesheets(db, admin)).OnPostReviewAsync(older.Id, false, null);
        Assert.False((await Timesheets(db, employee)).Locked);
    }

    [Fact]
    public void FixedWorkWeekUsesMondayAndFridayOrSunday()
    {
        var monday = new DateTime(2026, 12, 14);
        Assert.Equal(monday, TimesheetsModel.WeekStart(monday.AddDays(6)));
        Assert.Equal(monday.AddDays(7), TimesheetsModel.WeekStart(monday.AddDays(7)));
        Assert.Equal(monday.AddDays(4), TimesheetsModel.WeekEnd(monday, Array.Empty<TimeEntry>()));
        var saturday = new TimeEntry { StartUtc = DateTime.SpecifyKind(monday.AddDays(5), DateTimeKind.Utc) };
        Assert.Equal(monday.AddDays(6), TimesheetsModel.WeekEnd(monday, new[] { saturday }));
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Team Lead")]
    [InlineData("Manager")]
    [InlineData("Admin")]
    public async Task PersonalDraftChangesRequireOwnershipAndRespectRemarksAndLeaveRules(string role)
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var owner = User("owner", role);
        var other = User("other", "Admin");
        db.AddRange(owner, other);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, owner);

        await page.OnPostRecordAsync("Work execution", "Over two hours", page.Today, 2, 1, " ", "Save");
        Assert.Equal(TimesheetsModel.RemarksRequired, page.Notice);
        Assert.Empty(await db.TimeEntries.ToListAsync());
        await page.OnPostRecordAsync("Work execution", "Two hours", page.Today, 2, 0, null, "Save");
        var original = await db.TimeEntries.SingleAsync();
        await page.OnPostRecordAsync("Session", "Long session", page.Today, null, null, null, "Submit", "10:00", "12:01");
        Assert.Equal(TimesheetsModel.RemarksRequired, page.Notice);
        Assert.Single(await db.TimeEntries.ToListAsync());

        var outsider = await Timesheets(db, other);
        outsider.EditId = original.Id;
        Assert.Null(outsider.EditingDraft);
        await outsider.OnPostRecordAsync("Work review", "Other person's draft", page.Today, 1, 0, null, "Save", entryId: original.Id);
        await outsider.OnPostDeleteDraftAsync(original.Id);
        Assert.Equal("Two hours", original.Description);

        await page.OnPostRecordAsync("Work review", "Revised", page.Today, 3, 0, "Reviewed files", "Save", entryId: original.Id);
        Assert.Equal(180, original.WorkMinutes);
        Assert.Equal("Revised", original.Description);
        Assert.Equal("Draft", original.Status);

        await page.OnPostRecordAsync("Leave-sick", "Sick leave", page.Today, null, null, null, "Save", entryId: original.Id);
        Assert.Equal(0, original.WorkMinutes);
        Assert.Equal(original.StartUtc, original.EndUtc);
        await page.OnPostDeleteDraftAsync(original.Id);
        Assert.Empty(await db.TimeEntries.ToListAsync());
        Assert.Contains(await db.TimeEntryAudits.ToListAsync(), a => a.EntryId == original.Id && a.Action == "Delete draft");
    }

    [Fact]
    public async Task ManagerCanApproveOwnSubmittedEntryWithoutDepartment()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var manager = User("manager", "Manager");
        db.Add(manager);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, manager);
        await page.OnPostRecordAsync("Work execution", "My work", page.Today, 1, 0, null, "Save");
        var entry = await db.TimeEntries.SingleAsync();
        await page.OnPostReviewAsync(entry.Id, true, null);
        Assert.Equal("Draft", entry.Status);
        await page.OnPostSubmitAsync(entry.Id);
        await page.OnPostDeleteDraftAsync(entry.Id);
        await page.OnPostReviewAsync(entry.Id, false, null);
        Assert.Equal("Submitted", entry.Status);
        await page.OnPostReviewAsync(entry.Id, true, null);
        Assert.Equal("Approved", entry.Status);
        Assert.Equal(manager.Id, entry.ReviewedById);
        Assert.Contains(await db.TimeEntryAudits.ToListAsync(), a => a.EntryId == entry.Id && a.Action == "Self approve");
    }

    [Fact]
    public async Task TeamLeadTaskPickerOnlyListsAndAcceptsPersonalAssignments()
    {
        await using var fixture = await Fixture.Open();
        var db = fixture.Db;
        var lead = User("lead", "Team Lead");
        var other = User("other");
        var record = new MDEntity { RecordID = "MD-TEST" };
        var language = new DeliverableTask { Deliverable = record, AssignedUser = lead, Language = "English" };
        var own = Target(language, lead, "OWN");
        var notOwn = Target(language, other, "OTHER");
        var noTarget = new DeliverableTask { Deliverable = record, AssignedUser = lead, Language = "French" };
        db.AddRange(own, notOwn, noTarget);
        await db.SaveChangesAsync();
        var page = await Timesheets(db, lead);
        Assert.Contains(page.AssignedTasks, x => x.Key == $"target:{own.Id}");
        Assert.Contains(page.AssignedTasks, x => x.Key == $"task:{noTarget.Id}");
        Assert.DoesNotContain(page.AssignedTasks, x => x.Key == $"target:{notOwn.Id}");
        await page.OnPostRecordAsync("Work execution", "Other", page.Today, 1, 0, null, "Save", taskChoice: $"target:{notOwn.Id}");
        Assert.Empty(await db.TimeEntries.ToListAsync());
        await page.OnPostRecordAsync("Work execution", "My target", page.Today, 1, 0, null, "Save", taskChoice: $"target:{own.Id}");
        Assert.Equal(own.Id, (await db.TimeEntries.SingleAsync()).TargetId);
    }

    private static async Task<TimesheetsModel> Timesheets(QMSPortalDbContext db, PortalUser actor)
    {
        var http = new DefaultHttpContext();
        http.Items[typeof(AccessService)] = actor;
        var page = new TimesheetsModel(db) { PageContext = new PageContext { HttpContext = http } };
        page.TempData = new TempDataDictionary(http, new TestNotices());
        await page.OnGetAsync();
        return page;
    }

    private static PortalUser User(string name, string role = "User") =>
        new() { Username = name, FullName = name, Role = role, IsActive = true, IsApproved = true };

    private static DeliverableTarget Target(DeliverableTask task, PortalUser worker, string number) =>
        new() { Task = task, AssignedUser = worker, TargetNumber = number,
            Steps = Enumerable.Range(1, 14).Select(n => new TargetProgressStep { StepNumber = n }).ToList() };

    private sealed class Fixture(SqliteConnection connection, QMSPortalDbContext db) : IAsyncDisposable
    {
        public QMSPortalDbContext Db => db;
        public static async Task<Fixture> Open()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            return new Fixture(connection, db);
        }
        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
