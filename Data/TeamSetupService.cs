using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;

namespace QMSApplication.Data;

public sealed class TeamSetupService
{
    private readonly QMSPortalDbContext _db;
    public TeamSetupService(QMSPortalDbContext db) => _db = db;
    public static string Role(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "admin" => "Admin", "manager" => "Manager",
        "tl" or "teamlead" or "team lead" or "team lead (tl)" => "Team Lead",
        "member" or "user" => "User", _ => "Guest"
    };
    public IQueryable<Team> ManagedTeams(PortalUser actor)
    {
        return new AccessService(_db).ManagedTeams(actor);
    }

    public IQueryable<Team> MyTeamVisibleTeams(PortalUser actor) =>
        Role(actor.Role) == "Manager" ? ManagedTeams(actor).Where(t => t.DepartmentId.HasValue) : ManagedTeams(actor);

    public IQueryable<Team> PeopleManagementTeams(PortalUser actor) =>
        LimitManagerToDepartment(actor, new AccessService(_db).PeopleManagementTeams(actor));

    private static IQueryable<Team> LimitManagerToDepartment(PortalUser actor, IQueryable<Team> teams) =>
        Role(actor.Role) == "Manager"
            ? teams.Where(t => actor.DepartmentId.HasValue && t.DepartmentId == actor.DepartmentId)
            : teams;

    public IQueryable<PortalUser> VisiblePeople(PortalUser actor)
    {
        var people = _db.PortalUsers.Where(p => p.IsActive && p.IsApproved);
        return Role(actor.Role) == "Manager"
            ? people.Where(p => actor.DepartmentId.HasValue && p.DepartmentId == actor.DepartmentId)
            : people;
    }

    public static bool CanKeepDepartment(PortalUser actor, long? employeeDepartmentId, long? teamDepartmentId) =>
        Role(actor.Role) == "Admin" ||
        (employeeDepartmentId == teamDepartmentId &&
            (Role(actor.Role) == "Team Lead" ||
                (Role(actor.Role) == "Manager" && actor.DepartmentId.HasValue && employeeDepartmentId == actor.DepartmentId)));

    public IQueryable<Team> TeamDeletionScope(PortalUser actor)
    {
        var role = Role(actor.Role);
        return _db.Teams.Where(t => actor.IsActive && actor.IsApproved &&
            (role == "Admin" || (role == "Manager" && actor.DepartmentId.HasValue &&
             t.DepartmentId == actor.DepartmentId &&
             _db.TeamManagers.Any(m => m.TeamId == t.Id && m.UserId == actor.Id))));
    }

    public Task<string?> DeleteTeam(string actor, long teamId, Guid version, string confirmation, string reason) =>
        Run(actor, async user =>
        {
            var team = await TeamDeletionScope(user).SingleOrDefaultAsync(t => t.Id == teamId);
            if (team == null) return "Only Admin or the assigned Manager in this department can delete this team.";
            if (team.Version != version) return "The team changed. Refresh before deleting.";
            if (!string.Equals(confirmation.Trim(), team.Name, StringComparison.Ordinal))
                return "Type the exact team name to confirm deletion.";
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
                return "Enter a deletion reason of up to 500 characters.";
            if (await _db.MDRecords.AnyAsync(r => r.TeamId == teamId))
                return "This team owns deliverables. Keep the team to preserve access to its work.";

            var members = await _db.TeamMemberships.Where(m => m.TeamId == teamId).ToListAsync();
            var managers = await _db.TeamManagers.Where(m => m.TeamId == teamId).ToListAsync();
            var clearedAffiliations = Role(user.Role) == "Admin"
                ? await ChangeRosterDepartment(team, members.Select(m => m.UserId), null)
                : Array.Empty<long>();
            Audit(user, "Team deleted", new { TeamId = team.Id, team.Name, team.DepartmentId, team.LeadUserId,
                MemberIds = members.Select(m => m.UserId), ManagerIds = managers.Select(m => m.UserId),
                ClearedAffiliationIds = clearedAffiliations, Reason = reason.Trim() });
            _db.TeamMemberships.RemoveRange(members);
            _db.TeamManagers.RemoveRange(managers);
            _db.Teams.Remove(team);
            return null;
        });

    private async Task<string?> Run(string username, Func<PortalUser, Task<string?>> change)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            var actor = await _db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(x => x.IsActive && x.IsApproved && x.Username == username);
            if (actor == null) return "Your account is inactive or unavailable. Sign in again.";
            var error = await change(actor);
            if (error != null) { _db.ChangeTracker.Clear(); return error; }
            await _db.SaveChangesAsync(); await transaction.CommitAsync(); return null;
        }
        catch (DbUpdateConcurrencyException)
        { _db.ChangeTracker.Clear(); return "The team, member or deliverable changed. Reload before trying again."; }
        catch (DbUpdateException)
        { _db.ChangeTracker.Clear(); return "The change was not saved. Check for a duplicate team name or a lead already assigned elsewhere, then refresh."; }
    }
    private void Audit(PortalUser actor, string action, object details) => _db.TeamAuditEvents.Add(new TeamAuditEvent
    { TimestampUtc = DateTime.UtcNow, Username = actor.Username, Action = action, DetailsJson = JsonSerializer.Serialize(details) });
    private static string? AdminOnly(PortalUser actor) => Role(actor.Role) == "Admin" ? null : "Only Admin can change team setup or deliverable ownership.";
    public Task<string?> Create(string actor, string name, long? departmentId = null) =>
        Task.FromResult<string?>("Manual team creation is disabled. Teams are created with departments.");
    public Task<string?> SetLead(string actor, long teamId, long? leadId, Guid version, string? reason = null) => Run(actor, async user =>
    {
        if (Role(user.Role) is not ("Admin" or "Manager")) return "Only Admin and the team's Manager can change its lead.";
        var team = await PeopleManagementTeams(user).SingleOrDefaultAsync(x => x.Id == teamId);
        if (team == null) return "You need a current manager assignment for this team to change its lead.";
        if (team.Version != version) return "Team changed. Refresh the page.";
        var before = team.LeadUserId;
        long? previousTeamId = null;
        long? previousDepartmentId = null;
        if (reason?.Length > 500) return "Keep the reason within 500 characters.";
        if (leadId.HasValue)
        {
            var lead = await _db.PortalUsers.SingleOrDefaultAsync(x => x.Id == leadId && x.IsActive && x.IsApproved);
            if (lead == null || Role(lead.Role) != "Team Lead") return "Select an active account with the Team Lead role.";
            var source = await _db.Teams.SingleOrDefaultAsync(x => x.Id != teamId && x.LeadUserId == leadId);
            previousTeamId = source?.Id;
            previousDepartmentId = lead.DepartmentId;
            if (!await CanMoveFrom(user, source, lead.DepartmentId, team.DepartmentId))
                return "Choose a Team Lead already assigned to your department and from a team you manage, or ask an Admin to transfer this person.";
            if (source != null || (lead.DepartmentId.HasValue && lead.DepartmentId != team.DepartmentId))
            {
                if (string.IsNullOrWhiteSpace(reason)) return "Enter a reason to transfer this Team Lead.";
                if (before.HasValue && before != leadId) return "Clear the destination team's current lead before transferring another lead.";
            }
            if (source != null)
            {
                source.LeadUserId = null;
                source.Version = Guid.NewGuid();
                // Release the unique LeadUserId before assigning it to the destination, in the same transaction.
                await _db.SaveChangesAsync();
            }
            if (Role(user.Role) == "Admin") UpdateAffiliation(lead, team.DepartmentId);
        }
        var clearedFormerLeadDepartment = false;
        if (Role(user.Role) == "Admin" && before.HasValue && before != leadId && team.DepartmentId.HasValue)
        {
            var formerLead = await _db.PortalUsers.SingleOrDefaultAsync(p => p.Id == before.Value);
            if (formerLead != null && Role(formerLead.Role) == "Team Lead" && formerLead.DepartmentId == team.DepartmentId)
                clearedFormerLeadDepartment = UpdateAffiliation(formerLead, null);
        }
        team.LeadUserId = leadId; team.Version = Guid.NewGuid();
        Audit(user, previousTeamId.HasValue ? "Team lead transferred" : "Team lead changed", new {
            TeamId = teamId, Before = before, After = leadId, PreviousTeamId = previousTeamId,
            PreviousDepartmentId = previousDepartmentId, DepartmentId = team.DepartmentId,
            ClearedFormerLeadDepartment = clearedFormerLeadDepartment, Reason = reason?.Trim() });
        return null;
    });
    public Task<string?> SetDepartment(string actor, long teamId, long? departmentId, Guid version) => Run(actor, async user =>
    {
        if (AdminOnly(user) is string denied) return denied;
        if (departmentId.HasValue && !await _db.Departments.AnyAsync(x => x.Id == departmentId)) return "Choose an existing department.";
        var team = await _db.Teams.SingleOrDefaultAsync(x => x.Id == teamId);
        if (team == null || team.Version != version) return "Team changed or not found. Refresh the page.";
        if (departmentId.HasValue && await _db.Teams.AnyAsync(x => x.Id != teamId && x.DepartmentId == departmentId))
            return "This department already has a team.";
        var before = team.DepartmentId;
        if (before == departmentId) return null;
        var memberIds = await _db.TeamMemberships.Where(m => m.TeamId == teamId).Select(m => m.UserId).ToListAsync();
        var updatedAffiliations = await ChangeRosterDepartment(team, memberIds, departmentId);
        team.DepartmentId = departmentId;
        team.Version = Guid.NewGuid();
        Audit(user, "Team department changed", new { TeamId = teamId, Before = before, After = departmentId,
            UpdatedAffiliationIds = updatedAffiliations });
        return null;
    });
    public Task<string?> SetManager(string actor, long teamId, long managerId, bool remove, Guid version) => Run(actor, async user =>
    {
        if (AdminOnly(user) is string denied) return denied;
        var team = await _db.Teams.SingleOrDefaultAsync(x => x.Id == teamId);
        if (team == null || team.Version != version) return "Team changed or not found. Refresh the page.";
        var manager = await _db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == managerId && x.IsActive && x.IsApproved);
        if (!remove && (manager == null || Role(manager.Role) != "Manager")) return "Select an active account with the Manager role.";
        var link = await _db.TeamManagers.SingleOrDefaultAsync(x => x.TeamId == teamId && x.UserId == managerId);
        if (remove && link != null) _db.TeamManagers.Remove(link);
        if (!remove && link == null) _db.TeamManagers.Add(new TeamManager { TeamId = teamId, UserId = managerId });
        team.Version = Guid.NewGuid();
        Audit(user, remove ? "Manager removed" : "Manager assigned", new { TeamId = teamId, ManagerId = managerId }); return null;
    });
    public Task<string?> MoveMember(string actor, long memberId, long destinationId, long? expectedSourceId, string? reason) => Run(actor, async user =>
    {
        var destination = await PeopleManagementTeams(user).SingleOrDefaultAsync(x => x.Id == destinationId);
        if (destination == null) return "You can move members only into a team you manage or lead.";
        var member = await _db.PortalUsers.SingleOrDefaultAsync(x => x.Id == memberId && x.IsActive && x.IsApproved);
        if (member == null || Role(member.Role) != "User") return "Choose an active User account. Leadership assignments are managed separately by Admin.";
        var link = await _db.TeamMemberships.SingleOrDefaultAsync(x => x.UserId == memberId);
        if (link?.TeamId != expectedSourceId) return "This member's team changed. Refresh and review before transferring.";
        if (link?.TeamId == destinationId && member.DepartmentId == destination.DepartmentId)
            return "This member is already in that team and department.";
        var source = link == null ? null : await _db.Teams.SingleAsync(t => t.Id == link.TeamId);
        if (!await CanMoveFrom(user, source, member.DepartmentId, destination.DepartmentId))
            return "Ask an Admin to transfer this member from outside your team management scope.";
        if (reason?.Length > 500 || ((link != null || (member.DepartmentId.HasValue && member.DepartmentId != destination.DepartmentId)) && string.IsNullOrWhiteSpace(reason)))
            return "A transfer requires a reason of up to 500 characters.";
        var before = link?.TeamId;
        var previousDepartmentId = member.DepartmentId;
        if (link == null) _db.TeamMemberships.Add(new TeamMembership { UserId = memberId, TeamId = destinationId });
        else { link.TeamId = destinationId; link.Version = Guid.NewGuid(); }
        if (source != null && source.Id != destinationId) source.Version = Guid.NewGuid();
        if (Role(user.Role) == "Admin") UpdateAffiliation(member, destination.DepartmentId);
        destination.Version = Guid.NewGuid();
        Audit(user, before == null && !previousDepartmentId.HasValue ? "Member assigned" : "Member transferred", new {
            MemberId = memberId, Before = before, After = destinationId, PreviousDepartmentId = previousDepartmentId,
            DepartmentId = destination.DepartmentId, Reason = reason?.Trim() });
        return null;
    });
    private async Task<bool> CanMoveFrom(PortalUser actor, Team? source, long? currentDepartmentId, long? destinationDepartmentId)
    {
        if (Role(actor.Role) == "Admin") return true;
        if (!CanKeepDepartment(actor, currentDepartmentId, destinationDepartmentId)) return false;
        if (source == null) return true;
        if (source.DepartmentId != destinationDepartmentId) return false;
        return Role(actor.Role) == "Team Lead" ||
            await PeopleManagementTeams(actor).AnyAsync(t => t.Id == source.Id);
    }

    // Team managers may cover several teams. Their account department is managed independently.
    private async Task<long[]> ChangeRosterDepartment(Team team, IEnumerable<long> memberIds, long? departmentId)
    {
        var members = memberIds.ToHashSet();
        var roster = members.ToList();
        if (team.LeadUserId is long leadId) roster.Add(leadId);
        if (roster.Count == 0) return Array.Empty<long>();

        var people = await _db.PortalUsers.Where(p => roster.Contains(p.Id)).ToListAsync();
        var updatedIds = new List<long>();
        foreach (var person in people)
        {
            var role = Role(person.Role);
            var isRosterMember = (role == "User" && members.Contains(person.Id)) ||
                                 (role == "Team Lead" && team.LeadUserId == person.Id);
            if (isRosterMember && (!person.DepartmentId.HasValue || person.DepartmentId == team.DepartmentId) &&
                UpdateAffiliation(person, departmentId))
                updatedIds.Add(person.Id);
        }
        return updatedIds.ToArray();
    }

    private static bool UpdateAffiliation(PortalUser person, long? departmentId)
    {
        if (person.DepartmentId == departmentId) return false;
        person.DepartmentId = departmentId;
        person.Version = Guid.NewGuid();
        person.SecurityStamp = Guid.NewGuid();
        return true;
    }

    public Task<string?> RemoveMember(string actor, long memberId, long expectedTeamId, string? reason) => Run(actor, async user =>
    {
        var source = await PeopleManagementTeams(user).SingleOrDefaultAsync(x => x.Id == expectedTeamId);
        if (source == null) return "You cannot remove members from that team.";
        var link = await _db.TeamMemberships.SingleOrDefaultAsync(x => x.UserId == memberId && x.TeamId == expectedTeamId);
        if (link == null) return "Membership changed. Refresh the page.";
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) return "Enter a removal reason of up to 500 characters.";
        var member = await _db.PortalUsers.SingleOrDefaultAsync(p => p.Id == memberId);
        if (member == null || !CanKeepDepartment(user, member.DepartmentId, source.DepartmentId))
            return "Ask an Admin to remove this membership from outside your department scope.";
        var previousDepartmentId = member.DepartmentId;
        if (Role(user.Role) == "Admin" && Role(member.Role) == "User" && member.DepartmentId == source.DepartmentId)
            UpdateAffiliation(member, null);
        _db.TeamMemberships.Remove(link);
        source.Version = Guid.NewGuid();
        Audit(user, "Member unassigned", new { MemberId = memberId, Before = expectedTeamId,
            PreviousDepartmentId = previousDepartmentId, DepartmentId = member.DepartmentId, Reason = reason.Trim() });
        return null;
    });
    public Task<string?> MapDeliverable(string actor, long recordId, long? teamId, Guid version) => Run(actor, async user =>
    {
        if (AdminOnly(user) is string denied) return denied;
        if (teamId.HasValue && !await _db.Teams.AnyAsync(x => x.Id == teamId)) return "Choose an existing team.";
        var record = await _db.MDRecords.SingleOrDefaultAsync(x => x.Id == recordId);
        if (record == null || record.ConcurrencyToken != version) return "Deliverable changed or not found. Refresh the page.";
        var before = record.TeamId; record.TeamId = teamId; record.ConcurrencyToken = Guid.NewGuid();
        record.UpdatedAtUtc = DateTime.UtcNow; record.UpdatedBy = user.Username;
        Audit(user, "Deliverable team changed", new { record.RecordID, Before = before, After = teamId }); return null;
    });
}
