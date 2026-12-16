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
        manager.Department = department;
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
        await page.OnGetAsync();
        Assert.False(page.CanSetLeadership(team.Id));
        Assert.False(page.CanManagePeople(team.Id));
        Assert.True(page.CanSetLeadership(otherTeam.Id));

        Assert.Equal(lead.Id, (await db.Teams.SingleAsync(t => t.Id == team.Id)).LeadUserId);
        Assert.Equal(team.Id, (await db.TeamMemberships.SingleAsync()).TeamId);
        Assert.Equal("Example", (await new ProfileService(db).Load(manager)).Department);
        Assert.Null(await setup.MoveMember(manager.Username, candidate.Id, otherTeam.Id, null, null));
    }

    private static async Task<TimesheetsModel> Timesheets(QMSPortalDbContext db, PortalUser actor)
    {
        var http = new DefaultHttpContext();
        http.Items[typeof(AccessService)] = actor;
        var page = new TimesheetsModel(db) { PageContext = new PageContext { HttpContext = http } };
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
