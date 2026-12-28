using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Pages;
using QMSApplication.Security;
using Xunit;

public class BenchTests
{
    [Fact]
    public async Task ApprovalScopeReassignmentAndTransfer()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("ascii_general_ci", StringComparer.OrdinalIgnoreCase.Compare);
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var dept = new Department { Name = "Labelling", NormalizedName = "LABELLING" };
        var other = new Department { Name = "Quality", NormalizedName = "QUALITY" };
        PortalUser Add(string name, string role, Department? d)
        {
            var user = new PortalUser { Username = name, FullName = name, Role = role, Department = d };
            db.Add(user);
            return user;
        }
        var admin = Add("admin","Admin",null);
        var manager = Add("manager","Manager",dept);
        var outside = Add("outside","Manager",other);
        var one = Add("first","Team Lead",dept);
        var two = Add("second","TL",dept);
        var wrong = Add("wrong","Team Lead",other);
        var employee = Add("employee","User",null);
        employee.IsApproved = employee.IsActive = false;
        await db.SaveChangesAsync();
        MyTeamModel PageFor(PortalUser actor)
        {
            var http = new DefaultHttpContext();
            http.Items[typeof(AccessService)] = actor;
            return new MyTeamModel(db) { PageContext = new PageContext { HttpContext = http },
                TempData = new TempDataDictionary(http,new Notices()) };
        }
        var accounts = new AccountService(db);
        Task<string?> Approve(long? id) => accounts.Change(admin.Username, employee.Id,employee.Version,
            "User",true,true,id,false,"Test approval");
        Assert.NotNull(await Approve(null));
        Assert.Null(await Approve(dept.Id));
        var page = PageFor(manager);
        await page.OnGetAsync();
        Assert.Equal(1,page.Bench);
        Assert.Equal(2,page.Leads.Count);
        Assert.Empty(await new AccessService(db).Roster(one,dept.Id).Where(u => u.Id == employee.Id).ToListAsync());
        var original = employee.Version;
        foreach (var pair in new[] { (manager,wrong), (outside,one), (one,two), (employee,one), (manager,manager) })
        {
            var denied = await PageFor(pair.Item1).OnPostAssignAsync(employee.Id,pair.Item2.Id,original);
            Assert.Equal(403,Assert.IsType<StatusCodeResult>(denied).StatusCode);
        }
        Assert.IsType<RedirectToPageResult>(await page.OnPostAssignAsync(employee.Id,one.Id,original));
        Assert.Equal(one.Id,employee.TeamLeadId);
        Assert.Equal(409,Assert.IsType<ObjectResult>(await page.OnPostAssignAsync(employee.Id,two.Id,original)).StatusCode);
        Assert.IsType<RedirectToPageResult>(await page.OnPostAssignAsync(employee.Id,two.Id,employee.Version));
        var oldLead = PageFor(one);
        await oldLead.OnGetAsync();
        Assert.Empty(oldLead.Users);
        var next = PageFor(two);
        await next.OnGetAsync();
        Assert.Equal(employee.Id,Assert.Single(next.Users).Id);
        Assert.False(next.CanAssign);
        Assert.Null(await accounts.Change(admin.Username,two.Id,two.Version,"Team Lead",true,false,dept.Id,false,"Disable"));
        Assert.Null(employee.TeamLeadId);
        await page.OnPostAssignAsync(employee.Id,one.Id,employee.Version);
        Assert.Null(await Approve(other.Id));
        Assert.Null(employee.TeamLeadId);
        await page.OnGetAsync();
        Assert.Empty(page.Users);
        Assert.DoesNotContain(db.Model.GetEntityTypes(), e => e.GetTableName() is "Teams" or "TeamManagers" or "TeamMemberships");
        Assert.True(await db.ApplicationAuditEvents.AnyAsync(a => a.Action == "Department lead assignment"));
    }
    private sealed class Notices : ITempDataProvider
    {
        public IDictionary<string,object> LoadTempData(HttpContext context) => new Dictionary<string,object>();
        public void SaveTempData(HttpContext context,IDictionary<string,object> values) { }
    }
}
