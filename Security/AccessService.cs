using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Data;

namespace QMSApplication.Security;
public sealed class AccessService
{
    private readonly QMSPortalDbContext _db;
    public AccessService(QMSPortalDbContext db) => _db = db;
    public static bool KnownRole(PortalUser user) => new[]
    {
        "admin",
        "manager",
        "team lead",
        "teamlead",
        "tl",
        "team lead (tl)",
        "user",
        "member",
        "guest"
    }.Contains(user.Role.Trim().ToLowerInvariant());
    public static string Role(PortalUser user) => TeamSetupService.Role(user.Role);
    public static bool CanCreate(PortalUser user) => user.IsActive && user.IsApproved && new[]
    {
        "Admin",
        "Manager",
        "Team Lead"
    }.Contains(Role(user));
    public async Task<PortalUser?> Current(HttpContext context)
    {
        if (context.Items.TryGetValue(typeof(AccessService), out var cached))
            return cached as PortalUser;
        var name = context.Session.GetString("Username");
        var stamp = context.Session.GetString("SecurityStamp");
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(stamp))
            return null;
        var user = await _db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(x => x.Username == name && x.IsActive && x.IsApproved);
        if (user == null || !KnownRole(user) || user.SecurityStamp.ToString() != stamp)
        {
            context.Session.Clear();
            return null;
        }

        context.Session.SetString("UserRole", Role(user));
        context.Items[typeof(AccessService)] = user;
        return user;
    }

    public IQueryable<Department> WorkDepartments(PortalUser actor)
    {
        var admin = Role(actor) == "Admin";
        var allowed = CanCreate(actor);
        return _db.Departments.AsNoTracking().Where(d => allowed && (admin || d.Id == actor.DepartmentId));
    }

    public IQueryable<PortalUser> Roster(PortalUser actor, long departmentId)
    {
        var lead = Role(actor) == "Team Lead";
        var permitted = WorkDepartments(actor).Where(d => d.Id == departmentId);
        var eligible = _db.PortalUsers.AsNoTracking().Where(u => u.IsActive && u.IsApproved &&
            u.DepartmentId == departmentId && permitted.Any());
        var leads = eligible.Where(u => new[] { "team lead", "tl", "teamlead", "team lead (tl)" }
            .Contains(u.Role.Trim().ToLower())).Select(u => u.Id);
        return eligible.Where(u =>
            (new[] { "user", "member" }.Contains(u.Role.Trim().ToLower()) && u.TeamLeadId.HasValue &&
             leads.Contains(u.TeamLeadId.Value) && (!lead || u.TeamLeadId == actor.Id)) ||
            (lead && u.Id == actor.Id) ||
            (!lead && (leads.Contains(u.Id) || u.Role.Trim().ToLower() == "manager" || u.Id == actor.Id)));
    }

    public IQueryable<MDEntity> Records(PortalUser actor)
    {
        var role = Role(actor);
        var records = _db.MDRecords.AsNoTracking();
        if (!actor.IsActive || !actor.IsApproved || !KnownRole(actor))
            return records.Where(x => false);
        if (role is "Admin" or "Guest")
            return records;
        if (role is "Manager" or "Team Lead")
        {
            if (actor.DepartmentId is not long department) return records.Where(x => false);
            records = records.Where(x => x.OwningDepartmentId == department);
            if (role == "Manager") return records;
            var roster = Roster(actor, department);
            var ids = roster.Select(u => u.Id);
            // A shared deliverable is managed by the manager if it spans multiple leads.
            return records.Where(r => roster.Any(u => u.Username == r.AssignedTo ||
                (u.FullName != "" && u.FullName == r.AssignedTo &&
                !_db.PortalUsers.Any(o => o.Username == r.AssignedTo) &&
                _db.PortalUsers.Count(o => o.FullName == r.AssignedTo) == 1)) &&
                !_db.DeliverableTasks.Any(t => t.DeliverableId == r.Id &&
                    (!ids.Contains(t.AssignedUserId) || t.Targets.Any(y => !ids.Contains(y.AssignedUserId)))));
        }

        return records.Where(x => x.AssignedTo == actor.Username || (actor.FullName != "" && x.AssignedTo == actor.FullName && _db.PortalUsers.Count(u => u.FullName == actor.FullName) == 1 && !_db.PortalUsers.Any(u => u.Username == actor.FullName)) || _db.DeliverableTasks.Any(t => t.DeliverableId == x.Id && (t.AssignedUserId == actor.Id || t.Targets.Any(y => y.AssignedUserId == actor.Id))));
    }

    public IQueryable<DeliverableTarget> Targets(PortalUser actor)
    {
        var ids = Records(actor).Select(x => x.Id);
        var query = _db.DeliverableTargets.Where(x => ids.Contains(x.Task.DeliverableId));
        return Role(actor) == "User" ? query.Where(x => x.AssignedUserId == actor.Id) : query;
    }

    public async Task<bool> Manage(PortalUser actor, MDEntity record)
    {
        if (!CanCreate(actor)) return false;
        return Role(actor) == "Admin" || await Records(actor).AnyAsync(r => r.Id == record.Id);
    }
    public async Task<bool> Delete(PortalUser actor, MDEntity record) => (Role(actor)is "Admin" or "Manager") && await Manage(actor, record);
    public async Task<bool> ValidAssignments(PortalUser actor, long departmentId, string assignedTo, IEnumerable<DeliverableTask> tasks)
    {
        var users = await Roster(actor, departmentId).Select(x => new { x.Id, x.Username, x.FullName }).ToListAsync();
        var ids = users.Select(x => x.Id).ToHashSet();
        return (users.Any(x => x.Username == assignedTo) || (assignedTo != "" && users.Any(x => x.FullName == assignedTo) && !await _db.PortalUsers.AnyAsync(x => x.Username == assignedTo) && await _db.PortalUsers.CountAsync(x => x.FullName == assignedTo) == 1)) && tasks.All(t => ids.Contains(t.AssignedUserId) && t.Targets.All(x => ids.Contains(x.AssignedUserId)));
    }
}
