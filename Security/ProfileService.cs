using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
namespace QMSApplication.Security;

// Only personal details and the signed-in account's team relationships are exposed here.
public sealed class ProfileService(QMSPortalDbContext db)
{
    public sealed record TeamInfo(string Name, string? Department, string? Lead, List<string> Managers);
    public sealed record Details(string Username, string FullName, string? Email, string? MobileNumber, string Role, string? Department, List<TeamInfo> Teams, IReadOnlyList<string> DepartmentAffiliations);
    private IQueryable<Department> AffiliatedDepartments(PortalUser actor)
    {
        return db.Departments.AsNoTracking().Where(d => d.Id == actor.DepartmentId)
            .OrderByDescending(d => d.Id == actor.DepartmentId)
            .ThenBy(d => d.Name).ThenBy(d => d.Id);
    }

    public Task<List<string>> DepartmentAffiliations(PortalUser actor) =>
        AffiliatedDepartments(actor).Select(d => d.Name).ToListAsync();

    public async Task<Details> Load(PortalUser actor)
    {
        var role = AccessService.Role(actor);
        var affiliations = await AffiliatedDepartments(actor).Select(d => new { d.Id, d.Name }).ToListAsync();
        var department = affiliations.FirstOrDefault(d => d.Id == actor.DepartmentId)?.Name;
        var assignments = new List<TeamInfo>();
        if (department != null && role is ("User" or "Team Lead" or "Manager"))
        {
            var contacts = await db.PortalUsers.AsNoTracking().Where(u => u.IsApproved && u.IsActive &&
                u.DepartmentId == actor.DepartmentId && (u.Role.Trim().ToLower() == "manager" ||
                u.Id == actor.TeamLeadId || u.Id == actor.Id || role == "Manager"))
                .Select(u => new { u.Id, u.Role, u.FullName }).ToListAsync();
            var managers = contacts.Where(c => c.Role.Trim().ToLower() == "manager").Select(c => c.FullName).ToList();
            var leads = contacts.Where(c => QMSApplication.Data.TeamSetupService.Role(c.Role) == "Team Lead")
                .Select(c => c.FullName).ToList();
            assignments.Add(new TeamInfo(department, department,
                leads.Count > 0 ? string.Join(", ", leads) : role == "User" ? "Bench" : "Not assigned", managers));
        }
        return new(actor.Username, actor.FullName, actor.Email, actor.MobileNumber, role, department, assignments,
            affiliations.Select(d => d.Name).ToList());
    }
}
