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
        var isManager = AccessService.Role(actor) == "Manager";
        return db.Departments.AsNoTracking()
            .Where(d => d.Id == actor.DepartmentId || (isManager && db.TeamManagers.Any(m =>
                m.UserId == actor.Id && m.Team.DepartmentId == d.Id)))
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
        var assigned = await db.Teams.AsNoTracking().Where(t => (role == "Team Lead" && t.LeadUserId == actor.Id) ||
            db.TeamMemberships.Any(m => m.TeamId == t.Id && m.UserId == actor.Id) ||
            (role == "Manager" && db.TeamManagers.Any(m => m.TeamId == t.Id && m.UserId == actor.Id)) ||
            (role == "Manager" && actor.ManagerDepartmentScope && actor.DepartmentId != null && t.DepartmentId == actor.DepartmentId))
            .OrderBy(t => t.Name).Select(t => new { t.Id, t.Name, Department = t.Department == null ? null : t.Department.Name, Lead = t.LeadUser == null ? null : t.LeadUser.FullName }).ToListAsync();
        var ids = assigned.Select(t => t.Id).ToList();
        var managers = await db.TeamManagers.AsNoTracking().Where(m => ids.Contains(m.TeamId) && m.User.IsActive && m.User.IsApproved && m.User.Role.Trim().ToLower() == "manager").Select(m => new { m.TeamId, m.User.FullName }).ToListAsync();
        return new(actor.Username, actor.FullName, actor.Email, actor.MobileNumber, role, department,
            assigned.Select(t => new TeamInfo(t.Name, t.Department, t.Lead, managers.Where(m => m.TeamId == t.Id).Select(m => m.FullName).ToList())).ToList(),
            affiliations.Select(d => d.Name).ToList());
    }
}
