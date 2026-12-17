using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Pages;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class ReportsTests
{
    private static readonly DateTime Monday = new(2026, 12, 14);
    private static readonly DateTime MondayUtc = new(2026, 12, 13, 18, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ManagerReportsIncludeLeadMembersUnassignedAndHistoryWithoutOtherDepartments()
    {
        await using var fixture = await Fixture.Open();
        var model = fixture.Page(fixture.Manager);
        Assert.IsType<PageResult>(await model.OnGetAsync());
        Assert.Equal(Monday, model.RangeStart);
        Assert.Equal(Monday.AddDays(6), model.RangeEnd);
        Assert.Equal(5, model.Rows.Count);
        Assert.Equal(300L, model.TotalMinutes);
        Assert.Equal(4, model.EmployeeCount);
        Assert.Contains(model.Rows, r => r.Employee.Id == fixture.Lead.Id);
        Assert.Contains(model.Rows, r => r.Employee.Id == fixture.Unassigned.Id && r.Employee.Team == "No team assigned");
        Assert.Contains(model.Rows, r => r.Employee.Id == fixture.Inactive.Id);
        Assert.DoesNotContain(model.Employees, e => e.Id == fixture.Foreign.Id || e.Id == fixture.NoDepartment.Id || e.Id == fixture.Guest.Id);
        Assert.DoesNotContain(model.Teams, t => t.Id == fixture.ForeignTeam.Id);
        Assert.Equal(300L, Assert.Single(model.DepartmentTotals).Minutes);
        Assert.Equal(300L, model.TeamTotals.Sum(t => t.Minutes));
        Assert.Equal(300L, model.EmployeeTotals.Sum(t => t.Minutes));
        Assert.Equal(300L, model.ActivityTotals.Sum(t => t.Minutes));
        var manual = Assert.Single(model.Rows, r => r.Description == "Manual task");
        Assert.Null(manual.Start);
        Assert.Null(manual.End);
        Assert.Equal(90, manual.Minutes);
        var meeting = Assert.Single(model.Rows, r => r.Description == "Clocked meeting");
        Assert.Equal(Monday.AddHours(10), meeting.Start);
        Assert.Equal(Monday.AddHours(11), meeting.End);
        Assert.Equal(60, meeting.Minutes);
    }

    [Fact]
    public async Task TeamIndividualStatusActivityAndPeriodFiltersUseTheSameRecordsInExcel()
    {
        await using var fixture = await Fixture.Open();
        var model = fixture.Page(fixture.Manager);
        model.TeamId = fixture.OwnTeam.Id;
        await model.OnGetAsync();
        Assert.Equal(3, model.Employees.Count);
        Assert.Contains(model.Employees, e => e.Id == fixture.Lead.Id);
        Assert.DoesNotContain(model.Employees, e => e.Id == fixture.Unassigned.Id);
        Assert.Equal(4, model.Rows.Count);
        Assert.Equal(270L, model.TotalMinutes);

        model = fixture.Page(fixture.Manager);
        model.TeamId = fixture.OwnTeam.Id;
        model.EmployeeId = fixture.Worker.Id;
        model.Activity = "Task";
        model.Status = "Draft";
        model.Period = "Custom";
        model.From = model.To = Monday;
        await model.OnGetAsync();
        Assert.Equal(90L, model.TotalMinutes);
        Assert.Single(model.Rows);

        var result = Assert.IsType<FileContentResult>(await model.OnGetExportAsync());
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", result.ContentType);
        Assert.EndsWith(".xlsx", result.FileDownloadName);
        using var stream = new MemoryStream(result.FileContents);
        using var book = new XLWorkbook(stream);
        Assert.Equal(6, book.Worksheets.Count);
        var detail = book.Worksheet("Timesheets");
        Assert.Equal("Manual task", detail.Cell(2, 9).GetString());
        Assert.Equal("Draft", detail.Cell(2, 13).GetString());
        Assert.True(detail.Cell(2, 10).IsEmpty());
        Assert.True(detail.Cell(2, 11).IsEmpty());
        AssertDuration(detail.Cell(2, 12), 90);
        Assert.Equal("[h]:mm", detail.Cell(2, 12).Style.NumberFormat.Format);
        Assert.Equal(2, detail.LastRowUsed()!.RowNumber());
        AssertDuration(book.Worksheet("Employees").Cell(2, 6), 90);
        AssertDuration(book.Worksheet("Activities").Cell(2, 3), 90);
        AssertDuration(book.Worksheet("Departments").Cell(2, 3), 90);
        AssertDuration(book.Worksheet("Teams").Cell(2, 4), 90);
    }

    [Theory]
    [InlineData("Task", "Draft", 90)]
    [InlineData("Task", "Approved", 30)]
    [InlineData("Meeting", "Submitted", 60)]
    [InlineData("Training", "Approved", 75)]
    [InlineData("Session", "Rejected", 45)]
    [InlineData("Meeting", "Approved", 0)]
    public async Task ActivityAndApprovalStatusFiltersCanBeCombined(string activity, string status, int minutes)
    {
        await using var fixture = await Fixture.Open();
        var page = fixture.Page(fixture.Manager);
        page.Activity = activity;
        page.Status = status;
        await page.OnGetAsync();
        Assert.Equal((long)minutes, page.TotalMinutes);
        Assert.All(page.Rows, r => { Assert.Equal(activity, r.Activity); Assert.Equal(status, r.Status); });
        if (minutes == 0) Assert.Empty(page.Rows);
        Assert.IsType<FileContentResult>(await page.OnGetExportAsync());
    }

    [Fact]
    public async Task ManagerCannotForgeDepartmentTeamOrEmployeeFiltersAndUnassignedManagerCannotExport()
    {
        await using var fixture = await Fixture.Open();
        foreach (Action<ReportsModel> forge in new Action<ReportsModel>[]
        {
            p => p.DepartmentId = fixture.Foreign.DepartmentId,
            p => p.TeamId = fixture.ForeignTeam.Id,
            p => p.EmployeeId = fixture.Foreign.Id,
            p => p.EmployeeId = fixture.NoDepartment.Id,
            p => { p.TeamId = fixture.OwnTeam.Id; p.EmployeeId = fixture.Unassigned.Id; }
        })
        {
            var page = fixture.Page(fixture.Manager);
            forge(page);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await page.OnGetAsync()).StatusCode);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await page.OnGetExportAsync()).StatusCode);
        }
        var managerWithoutDepartment = new PortalUser { Role = "Manager", Username = "missing-department" };
        var denied = fixture.Page(managerWithoutDepartment);
        await denied.OnGetAsync();
        Assert.Empty(denied.Rows);
        Assert.NotNull(denied.FilterError);
        Assert.IsType<BadRequestObjectResult>(await denied.OnGetExportAsync());
        foreach (var user in new[] { fixture.Lead, fixture.Worker, fixture.Guest })
        {
            var page = fixture.Page(user);
            Assert.Equal("/AccessDenied", Assert.IsType<RedirectToPageResult>(await page.OnGetAsync()).PageName);
            Assert.Equal("/AccessDenied", Assert.IsType<RedirectToPageResult>(await page.OnGetExportAsync()).PageName);
        }
    }

    [Fact]
    public async Task AdminCanFilterDepartmentsAndPeriodsRespectIstMidnightIncludingEndDate()
    {
        await using var fixture = await Fixture.Open();
        var page = fixture.Page(fixture.Admin);
        await page.OnGetAsync();
        Assert.True(page.IsAdmin);
        Assert.Equal(2, page.Departments.Count);
        Assert.Contains(page.Rows, r => r.Employee.Id == fixture.Foreign.Id);
        Assert.Contains(page.Rows, r => r.Employee.Id == fixture.NoDepartment.Id);
        Assert.DoesNotContain(page.Rows, r => r.Employee.Id == fixture.Guest.Id);

        page = fixture.Page(fixture.Admin);
        page.DepartmentId = fixture.Foreign.DepartmentId;
        await page.OnGetAsync();
        Assert.NotEmpty(page.Rows);
        Assert.All(page.Rows, r => Assert.Equal(fixture.Foreign.DepartmentId, r.Employee.DepartmentId));

        page = fixture.Page(fixture.Manager);
        page.Period = "Daily";
        await page.OnGetAsync();
        Assert.Equal(Monday, page.RangeEnd);
        Assert.Equal(4, page.Rows.Count);
        Assert.Equal(255L, page.TotalMinutes);
        page = fixture.Page(fixture.Manager);
        page.Period = "Monthly";
        await page.OnGetAsync();
        Assert.Equal(new DateTime(2026, 12, 1), page.RangeStart);
        Assert.Equal(new DateTime(2026, 12, 31), page.RangeEnd);
        Assert.Equal(7, page.Rows.Count);
        page = fixture.Page(fixture.Manager);
        page.Period = "Custom";
        page.From = Monday.AddDays(1);
        page.To = Monday;
        await page.OnGetAsync();
        Assert.NotNull(page.FilterError);
        Assert.Empty(page.Rows);
        Assert.IsType<BadRequestObjectResult>(await page.OnGetExportAsync());
    }

    private static void AssertDuration(IXLCell cell, int minutes)
    {
        // ClosedXML can reopen a numeric duration as either a number or a TimeSpan.
        var actual = cell.DataType == XLDataType.TimeSpan ? cell.GetTimeSpan().TotalMinutes : cell.GetDouble() * 1440;
        Assert.Equal((double)minutes, actual, 7);
    }

    private sealed class Fixture(SqliteConnection connection, QMSPortalDbContext db) : IAsyncDisposable
    {
        public PortalUser Manager { get; private set; } = null!;
        public PortalUser Admin { get; private set; } = null!;
        public PortalUser Lead { get; private set; } = null!;
        public PortalUser Worker { get; private set; } = null!;
        public PortalUser Unassigned { get; private set; } = null!;
        public PortalUser Inactive { get; private set; } = null!;
        public PortalUser Foreign { get; private set; } = null!;
        public PortalUser NoDepartment { get; private set; } = null!;
        public PortalUser Guest { get; private set; } = null!;
        public Team OwnTeam { get; private set; } = null!;
        public Team ForeignTeam { get; private set; } = null!;

        public ReportsModel Page(PortalUser actor)
        {
            var http = new DefaultHttpContext();
            http.Items[typeof(AccessService)] = actor;
            return new ReportsModel(db)
            {
                PageContext = new PageContext { HttpContext = http },
                Period = "Weekly", ReferenceDate = Monday
            };
        }

        public static async Task<Fixture> Open()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var f = new Fixture(connection, db);
            var own = new Department { Name = "Own", NormalizedName = "OWN" };
            var other = new Department { Name = "Other", NormalizedName = "OTHER" };
            PortalUser User(string name, string role, Department? department) =>
                new() { Username = name, FullName = name, Role = role, Department = department };
            f.Manager = User("manager", "Manager", own);
            f.Admin = User("admin", "Admin", null);
            f.Lead = User("lead", "Team Lead", own);
            f.Worker = User("worker", "User", own);
            f.Unassigned = User("unassigned", "User", own);
            f.Inactive = User("inactive", "User", own);
            f.Inactive.IsActive = false;
            f.Foreign = User("FOREIGN", "User", other);
            f.NoDepartment = User("no-dept", "User", null);
            f.Guest = User("guest", "Guest", own);
            f.OwnTeam = new Team { Name = "Own team", NormalizedName = "OWN TEAM", Department = own, LeadUser = f.Lead };
            f.ForeignTeam = new Team { Name = "Other team", NormalizedName = "OTHER TEAM", Department = other };
            db.AddRange(f.Manager, f.Admin, f.Lead, f.Worker, f.Unassigned, f.Inactive, f.Foreign, f.NoDepartment, f.Guest,
                f.OwnTeam, f.ForeignTeam,
                new TeamMembership { Team = f.OwnTeam, User = f.Worker },
                new TeamMembership { Team = f.OwnTeam, User = f.Inactive },
                // Even a stale cross-department membership and manager link must not leak data.
                new TeamMembership { Team = f.OwnTeam, User = f.Foreign },
                new TeamManager { Team = f.ForeignTeam, User = f.Manager });
            TimeEntry Entry(PortalUser user, string description, int minutes, string kind = "Task", string status = "Approved", int offset = 0) =>
                new() { User = user, Description = description, Status = status, Kind = kind, Category = "Recorded",
                    StartUtc = MondayUtc.AddDays(offset), EndUtc = MondayUtc.AddDays(offset), WorkMinutes = minutes, CreatedUtc = MondayUtc };
            db.AddRange(
                Entry(f.Worker, "Manual task", 90, status: "Draft"),
                new TimeEntry { User = f.Lead, Kind = "Meeting", Description = "Clocked meeting", Status = "Submitted",
                    StartUtc = MondayUtc.AddHours(10), EndUtc = MondayUtc.AddHours(11), WorkMinutes = 60, CreatedUtc = MondayUtc },
                Entry(f.Worker, "Training", 75, "Training", "Approved"),
                Entry(f.Inactive, "Historical", 45, "Session", "Rejected", 6),
                Entry(f.Unassigned, "Unassigned employee", 30),
                Entry(f.Foreign, "FOREIGN record", 600),
                Entry(f.NoDepartment, "Other unassigned department", 45),
                Entry(f.Guest, "Guest record", 120),
                Entry(f.Worker, "Before week", 10, offset: -1),
                Entry(f.Worker, "Next week", 20, offset: 7));
            await db.SaveChangesAsync();
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
