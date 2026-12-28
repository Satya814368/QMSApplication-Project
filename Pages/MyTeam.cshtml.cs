using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
using System.Data;
using System.Text.Json;

namespace QMSApplication.Pages;

public class MyTeamModel(QMSPortalDbContext db) : PageModel
{
    public sealed record Person(long Id, string Name, string Username, string? Email,
        long Department, long? Lead, Guid Version);
    public List<Person> Users { get; private set; } = new();
    public List<Person> Leads { get; private set; } = new();
    public Dictionary<long,string> Departments { get; private set; } = new();
    public List<Person> AvailableManagers { get; private set; } = new();
    public List<Person> AvailableLeads { get; private set; } = new();
    public List<Person> Managers { get; private set; } = new();
    public List<ApplicationAuditEvent> Audits { get; private set; } = new();
    public bool IsManager { get; private set; }
    public bool IsAdmin { get; private set; }
    public bool CanAssign { get; private set; }
    public string Filter { get; private set; } = "All";
    public int Bench => Users.Count(x => x.Lead == null);

    public async Task<IActionResult> OnGetAsync(string? filter = null)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor == null) return RedirectToPage("/Login");
        var role = AccessService.Role(actor);
        if (role is not ("Admin" or "Manager" or "Team Lead")) return StatusCode(403);
        IsAdmin = role == "Admin";
        IsManager = role == "Manager";
        CanAssign = IsAdmin || IsManager;
        Filter = CanAssign && filter is ("Assigned" or "Bench") ? filter : "All";
        Departments = await db.Departments.Where(d => role == "Admin" || d.Id == actor.DepartmentId)
            .ToDictionaryAsync(d => d.Id, d => d.Name);
        var people = await db.PortalUsers.AsNoTracking()
            .Where(u => u.IsActive && u.IsApproved && u.DepartmentId != null &&
                (role == "Admin" || u.DepartmentId == actor.DepartmentId) &&
                (role != "Team Lead" || u.TeamLeadId == actor.Id || u.Id == actor.Id))
            .OrderBy(u => u.FullName).ThenBy(u => u.Username)
            .Select(u => new { u.Role, Person = new Person(u.Id,u.FullName,u.Username,u.Email,
                u.DepartmentId!.Value,u.TeamLeadId,u.Version) }).ToListAsync();
        Leads = people.Where(p => QMSApplication.Data.TeamSetupService.Role(p.Role) == "Team Lead")
            .Select(p => p.Person).ToList();
        Users = people.Where(p => QMSApplication.Data.TeamSetupService.Role(p.Role) == "User")
            .Select(p => p.Person).ToList();
        // Department managers are shown as leadership context, not editable memberships.
        Managers = await db.PortalUsers.AsNoTracking()
            .Where(u => u.IsActive && u.IsApproved && u.DepartmentId != null &&
                (role == "Admin" || u.DepartmentId == actor.DepartmentId) &&
                u.Role.Trim().ToLower() == "manager")
            .OrderBy(u => u.FullName).ThenBy(u => u.Username)
            .Select(u => new Person(u.Id, u.FullName, u.Username, u.Email,
                u.DepartmentId!.Value, u.TeamLeadId, u.Version)).ToListAsync();
        if (IsAdmin)
        {
            var available = await db.PortalUsers.AsNoTracking()
                .Where(u => u.IsActive && u.IsApproved && u.DepartmentId == null)
                .OrderBy(u => u.FullName).ThenBy(u => u.Username).ToListAsync();
            AvailableManagers = available.Where(u => AccessService.Role(u) == "Manager")
                .Select(u => new Person(u.Id, u.FullName, u.Username, u.Email, 0, null, u.Version)).ToList();
            AvailableLeads = available.Where(u => AccessService.Role(u) == "Team Lead")
                .Select(u => new Person(u.Id, u.FullName, u.Username, u.Email, 0, null, u.Version)).ToList();
            Audits = await db.ApplicationAuditEvents.AsNoTracking()
                .Where(a => a.Action == "Department lead assignment" ||
                    a.Action == "Department assignments cleared" || a.Action == "Department leadership changed")
                .OrderByDescending(a => a.Id).Take(50).ToListAsync();
        }
        return Page();
    }

    public async Task<IActionResult> OnPostLeadershipAsync(long departmentId, long candidateId, long? previousId, string role, Guid candidateVersion, Guid? previousVersion)
    {
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor == null || AccessService.Role(actor) != "Admin") return StatusCode(403);
        if (!ModelState.IsValid || role is not ("Manager" or "Team Lead") || candidateId == previousId) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (!await db.PortalUsers.AnyAsync(u => u.Id == actor.Id && u.SecurityStamp == actor.SecurityStamp && u.IsActive && u.IsApproved && u.Role.Trim().ToLower() == "admin")) return StatusCode(403);
        if (!await db.Departments.AnyAsync(d => d.Id == departmentId)) return BadRequest();
        var candidate = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == candidateId);
        if (candidate == null || !candidate.IsActive || !candidate.IsApproved || candidate.DepartmentId != null || AccessService.Role(candidate) != role) return StatusCode(403);
        if (candidate.Version != candidateVersion) return StatusCode(409);
        PortalUser? previous = null;
        if (previousId.HasValue)
        {
            previous = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == previousId);
            if (previous == null || !previous.IsActive || !previous.IsApproved || previous.DepartmentId != departmentId || AccessService.Role(previous) != role) return StatusCode(403);
            if (previous.Version != previousVersion) return StatusCode(409);
        }
        candidate.DepartmentId = departmentId;
        candidate.TeamLeadId = null;
        candidate.ManagerDepartmentScope = role == "Manager";
        candidate.SecurityStamp = Guid.NewGuid();
        candidate.Version = Guid.NewGuid();
        if (previous != null)
        {
            var members = await db.PortalUsers.Where(u => u.TeamLeadId == previous.Id).ToListAsync();
            foreach (var member in members)
            {
                member.TeamLeadId = role == "Team Lead" && member.DepartmentId == departmentId && member.Id != candidateId ? candidateId : null;
                member.Version = Guid.NewGuid();
            }
            previous.DepartmentId = null;
            previous.TeamLeadId = null;
            previous.ManagerDepartmentScope = false;
            previous.SecurityStamp = Guid.NewGuid();
            previous.Version = Guid.NewGuid();
        }
        var changedIds = new[] { candidateId, previousId ?? candidateId };
        var grants = await db.PasswordResetRequests.Where(x => changedIds.Contains(x.UserId) && !x.IsClosed).ToListAsync();
        foreach (var grant in grants) { grant.IsClosed = true; grant.Version = Guid.NewGuid(); }
        db.ApplicationAuditEvents.Add(new ApplicationAuditEvent { Username = actor.Username, TimestampUtc = DateTime.UtcNow, Action = "Department leadership changed", DetailsJson = JsonSerializer.Serialize(new { departmentId, role, candidateId, previousId }) });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException) { return StatusCode(409); }
        TempData["RosterNotice"] = "Department leadership saved. Changed leaders must sign in again.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveLeadershipAsync(long departmentId, long leaderId, string role, Guid version)
    {
        if (!ModelState.IsValid || role is not ("Manager" or "Team Lead")) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor == null || AccessService.Role(actor) != "Admin") return StatusCode(403);
        if (!await db.PortalUsers.AnyAsync(u => u.Id == actor.Id && u.SecurityStamp == actor.SecurityStamp && u.IsActive && u.IsApproved && u.Role.Trim().ToLower() == "admin")) return StatusCode(403);
        var leader = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == leaderId);
        if (leader == null || !leader.IsActive || !leader.IsApproved || leader.DepartmentId != departmentId || AccessService.Role(leader) != role) return StatusCode(403);
        if (leader.Version != version) return StatusCode(409);
        var members = await db.PortalUsers.Where(u => u.TeamLeadId == leaderId).ToListAsync();
        foreach (var member in members)
        {
            member.TeamLeadId = null;
            member.Version = Guid.NewGuid();
        }
        leader.DepartmentId = null;
        leader.TeamLeadId = null;
        leader.ManagerDepartmentScope = false;
        leader.SecurityStamp = Guid.NewGuid();
        leader.Version = Guid.NewGuid();
        var grants = await db.PasswordResetRequests.Where(x => x.UserId == leaderId && !x.IsClosed).ToListAsync();
        foreach (var grant in grants) { grant.IsClosed = true; grant.Version = Guid.NewGuid(); }
        db.ApplicationAuditEvents.Add(new ApplicationAuditEvent { Username = actor.Username, TimestampUtc = DateTime.UtcNow, Action = "Department leadership changed", DetailsJson = JsonSerializer.Serialize(new { departmentId, role, leaderId, operation = "Remove", clearedAssignments = members.Count }) });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException) { return StatusCode(409); }
        TempData["RosterNotice"] = "Leadership removed. Department assignment cleared; account role retained. Sign in again.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAssignAsync(long userId, long? leadId, Guid version, string? filter = null)
    {
        if (!ModelState.IsValid || leadId == null || leadId < 0) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        Response.Headers["Cache-Control"] = "no-store";
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor != null)
        {
            var stamp = actor.SecurityStamp;
            var actorId = actor.Id;
            actor = await db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actorId &&
                u.SecurityStamp == stamp && u.IsActive && u.IsApproved);
        }
        if (actor == null || AccessService.Role(actor) is not ("Manager" or "Admin")) return StatusCode(403);
        var user = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == userId);
        if (user == null || !user.IsApproved || !user.IsActive || AccessService.Role(user) != "User" ||
            user.DepartmentId == null || (AccessService.Role(actor) == "Manager" && user.DepartmentId != actor.DepartmentId))
            return StatusCode(403);
        if (version != user.Version) return new ObjectResult("Assignment changed. Reload before trying again.") { StatusCode = 409 };
        if (leadId != 0)
        {
            var lead = await db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == leadId);
            if (lead == null || !lead.IsApproved || !lead.IsActive || lead.DepartmentId != user.DepartmentId ||
                AccessService.Role(lead) != "Team Lead") return StatusCode(403);
        }
        else leadId = null;
        if (user.TeamLeadId != leadId)
        {
            db.ApplicationAuditEvents.Add(new ApplicationAuditEvent { Username = actor.Username, TimestampUtc = DateTime.UtcNow,
                Action = "Department lead assignment", DetailsJson = JsonSerializer.Serialize(new
                { userId, user.DepartmentId, Previous = user.TeamLeadId, Next = leadId }) });
            user.TeamLeadId = leadId;
            user.Version = Guid.NewGuid();
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return new ObjectResult("Assignment changed. Reload the page.") { StatusCode = 409 }; }
        }
        await tx.CommitAsync();
        TempData["RosterNotice"] = leadId == null ? "Employee returned to Bench." : "Team Lead saved.";
        return RedirectToPage(new { filter });
    }
}
