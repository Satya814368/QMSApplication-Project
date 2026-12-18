using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;

namespace QMSApplication.Security;
public sealed class AccountService
{
    private readonly QMSPortalDbContext _db;
    public static readonly string[] Roles =
    {
        "Admin",
        "Manager",
        "Team Lead",
        "User",
        "Guest"
    };
    public AccountService(QMSPortalDbContext db) => _db = db;
    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private void Audit(string actor, string action, object value) => _db.TeamAuditEvents.Add(new TeamAuditEvent { TimestampUtc = DateTime.UtcNow, Username = actor, Action = action, DetailsJson = JsonSerializer.Serialize(value) });
    private async Task<PortalUser?> Admin(string name) => await _db.PortalUsers.AsNoTracking().SingleOrDefaultAsync(x => x.Username == name && x.IsActive && x.IsApproved && x.Role.Trim().ToLower() == "admin");
    public async Task<string?> Change(string actorName, long id, Guid version, string role, bool approved, bool active, long? departmentId, bool departmentScope, string reason)
    {
        if (!Roles.Contains(role) || string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            return "Choose a valid role and provide a reason (up to 500 characters).";
        if (active && !approved)
            return "Approve an account before activating it.";
        // A checkbox left on while changing roles must never retain manager access.
        departmentScope = role == "Manager" && departmentScope;
        if (departmentScope && !departmentId.HasValue)
            return "Department scope requires a Manager and a department.";
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            if (await Admin(actorName) == null)
                return "Only an active Admin can manage users and roles.";
            if (departmentId.HasValue && !await _db.Departments.AnyAsync(x => x.Id == departmentId))
                return "Choose an existing department.";
            var user = await _db.PortalUsers.SingleOrDefaultAsync(x => x.Id == id);
            if (user == null || user.Version != version)
                return "This account changed. Refresh before saving.";
            if (AccessService.Role(user) == "Admin" && user.IsActive && user.IsApproved && (role != "Admin" || !active || !approved))
            {
                if (await _db.PortalUsers.CountAsync(x => x.IsActive && x.IsApproved && x.Role.Trim().ToLower() == "admin") <= 1)
                    return "Keep at least one active, approved Admin. Assign another Admin first.";
            }

            var before = new
            {
                user.Role,
                user.IsApproved,
                user.IsActive,
                user.DepartmentId,
                user.ManagerDepartmentScope
            };
            if (AccessService.Role(user) != role)
            {
                var leads = await _db.Teams.Where(x => x.LeadUserId == id).ToListAsync();
                foreach (var team in leads)
                {
                    team.LeadUserId = null;
                    team.Version = Guid.NewGuid();
                }

                _db.TeamManagers.RemoveRange(await _db.TeamManagers.Where(x => x.UserId == id).ToListAsync());
                _db.TeamMemberships.RemoveRange(await _db.TeamMemberships.Where(x => x.UserId == id).ToListAsync());
            }

            if (AccessService.Role(user) == role && user.DepartmentId != departmentId && role is ("User" or "Team Lead"))
            {
                var membership = await _db.TeamMemberships.SingleOrDefaultAsync(m => m.UserId == id);
                var oldTeam = role == "Team Lead"
                    ? await _db.Teams.SingleOrDefaultAsync(t => t.LeadUserId == id)
                    : (membership == null ? null : await _db.Teams.SingleAsync(t => t.Id == membership.TeamId));
                var destinations = departmentId.HasValue
                    ? await _db.Teams.Where(t => t.DepartmentId == departmentId).Take(2).ToListAsync()
                    : new List<Team>();
                if (destinations.Count > 1) return "Use My Team to select the specific destination team.";
                var destination = destinations.SingleOrDefault();
                if (departmentId.HasValue && destination == null && oldTeam != null)
                    return "The destination department has no team. Set up its team before transferring this account.";
                if (role == "Team Lead" && active && approved && destination?.LeadUserId is long existingLead && existingLead != id)
                    return "Clear the destination team's current lead before transferring another lead.";

                if (oldTeam != null && oldTeam.Id != destination?.Id)
                {
                    oldTeam.Version = Guid.NewGuid();
                    if (role == "Team Lead")
                    {
                        oldTeam.LeadUserId = null;
                        // Release the unique lead assignment inside the transaction before assigning the destination.
                        await _db.SaveChangesAsync();
                    }
                }
                if (role == "Team Lead" && destination != null && active && approved)
                    destination.LeadUserId = id;
                if (role == "User")
                {
                    if (destination == null || !active || !approved)
                    {
                        if (membership != null) _db.TeamMemberships.Remove(membership);
                    }
                    else if (membership == null)
                        _db.TeamMemberships.Add(new TeamMembership { TeamId = destination.Id, UserId = id });
                    else
                    {
                        membership.TeamId = destination.Id;
                        membership.Version = Guid.NewGuid();
                    }
                }
                if (destination != null) destination.Version = Guid.NewGuid();
                Audit(actorName, "Department transfer", new { UserId = id, FromDepartmentId = user.DepartmentId,
                    ToDepartmentId = departmentId, FromTeamId = oldTeam?.Id, ToTeamId = destination?.Id, Reason = reason.Trim() });
            }

            user.Role = role;
            user.IsApproved = approved;
            user.IsActive = active;
            user.DepartmentId = departmentId;
            user.ManagerDepartmentScope = departmentScope;
            user.SecurityStamp = Guid.NewGuid();
            user.Version = Guid.NewGuid();
            var grants = await _db.PasswordResetRequests.Where(x => x.UserId == id && !x.IsClosed).ToListAsync();
            foreach (var grant in grants)
            {
                grant.IsClosed = true;
                grant.Version = Guid.NewGuid();
            }

            Audit(actorName, "Account permissions changed", new { UserId = id, Before = before, After = new { role, approved, active, departmentId, departmentScope }, Reason = reason.Trim() });
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return null;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return "The account changed concurrently. No changes were saved; refresh and retry.";
        }
    }

    public async Task<string?> DeleteUser(string actorName, long id, Guid version, string confirmation, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            return "Enter a deletion reason of up to 500 characters.";
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            var actor = await Admin(actorName);
            if (actor == null) return "Only an active, approved Admin can delete users.";
            var user = await _db.PortalUsers.SingleOrDefaultAsync(x => x.Id == id);
            if (user == null || user.Version != version) return "This account changed or was removed. Refresh before deleting.";
            if (user.Id == actor.Id) return "You cannot delete your own signed-in account.";
            if (!string.Equals(confirmation?.Trim(), user.Username, StringComparison.Ordinal)) return "Type the exact username to confirm deletion.";
            if (AccessService.Role(user) == "Admin" && user.IsActive && user.IsApproved &&
                await _db.PortalUsers.CountAsync(x => x.IsActive && x.IsApproved && x.Role.Trim().ToLower() == "admin") <= 1)
                return "The last active, approved Admin cannot be deleted.";

            // Keep the identity behind assigned work, approvals and audit history.
            var hasLinks = await _db.TeamManagers.AnyAsync(x => x.UserId == id) ||
                await _db.TeamMemberships.AnyAsync(x => x.UserId == id) ||
                await _db.Teams.AnyAsync(x => x.LeadUserId == id || x.CreatedBy == user.Username) ||
                await _db.DeliverableTasks.AnyAsync(x => x.AssignedUserId == id || x.CreatedBy == user.Username) ||
                await _db.DeliverableTargets.AnyAsync(x => x.AssignedUserId == id || x.UpdatedBy == user.Username) ||
                await _db.MDRecords.AnyAsync(x => x.AssignedTo == user.Username ||
                    (user.FullName != "" && x.AssignedTo == user.FullName) || x.CreatedBy == user.Username || x.UpdatedBy == user.Username) ||
                await _db.MDAuditLogs.AnyAsync(x => x.Username == user.Username) ||
                await _db.TeamAuditEvents.AnyAsync(x => x.Username == user.Username && x.Action != "Registration pending approval") ||
                await _db.ImportBatches.AnyAsync(x => x.ImportedBy == user.Username) ||
                await _db.NotificationUserStatuses.AnyAsync(x => x.Username == user.Username);
            if (hasLinks) return "This user has team links, assigned work or recorded history. For an employee who left, uncheck Active, enter a reason and Save account. Reassign remaining work separately; history will be preserved.";

            _db.PasswordRecoveryChallenges.RemoveRange(await _db.PasswordRecoveryChallenges.Where(x => x.UserId == id).ToListAsync());
            _db.PasswordResetRequests.RemoveRange(await _db.PasswordResetRequests.Where(x => x.UserId == id).ToListAsync());
            Audit(actorName, "Account deleted", new { UserId = id, user.Username, user.FullName, user.Role, user.IsActive, Reason = reason.Trim() });
            _db.PortalUsers.Remove(user);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return null;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return "The account changed or gained a related record. Nothing was deleted. Refresh; deactivate the account if it has work history.";
        }
    }

    public async Task<string?> DeleteDepartment(string actorName, long id, string confirmation, string reason, bool clearAssignments = false)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            return "Enter a deletion reason of up to 500 characters.";
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            if (await Admin(actorName) == null) return "Only an active, approved Admin can delete departments.";
            var department = await _db.Departments.SingleOrDefaultAsync(x => x.Id == id);
            if (department == null) return "Department was already removed. Refresh the page.";
            if (!string.Equals(confirmation?.Trim(), department.Name, StringComparison.Ordinal)) return "Type the exact department name to confirm deletion.";
            var users = await _db.PortalUsers.Where(x => x.DepartmentId == id).ToListAsync();
            var teams = await _db.Teams.Where(x => x.DepartmentId == id).ToListAsync();
            if (!clearAssignments && (users.Count > 0 || teams.Count > 0))
                return $"This department still has {users.Count} user assignment(s) and {teams.Count} team assignment(s). Confirm clearing those assignments before deleting it.";
            var clearedUsers = users.Select(u => new { u.Id, u.ManagerDepartmentScope }).ToArray();
            foreach (var user in users)
            {
                user.DepartmentId = null;
                user.ManagerDepartmentScope = false;
                user.Version = Guid.NewGuid();
                user.SecurityStamp = Guid.NewGuid();
            }
            foreach (var team in teams)
            {
                team.DepartmentId = null;
                team.Version = Guid.NewGuid();
            }
            if (users.Count > 0 || teams.Count > 0) await _db.SaveChangesAsync();

            Audit(actorName, "Department deleted", new { DepartmentId = id, department.Name, ClearedUsers = clearedUsers,
                ClearedTeamIds = teams.Select(t => t.Id), Reason = reason.Trim() });
            _db.Departments.Remove(department);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return null;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return "The department or its assignments changed. Nothing was deleted. Refresh and try again.";
        }
    }

    // Retired link API: retained to reject stale callers after an application update.
    public Task<(string? Token, string? Error)> IssueReset(string actor, long id)
        => Task.FromResult<(string?, string?)>((null, "Reset links are no longer issued. Use Forgot password to receive an email OTP."));
    public Task<string?> Reset(string token, string password)
        => Task.FromResult<string?>("Reset links are no longer accepted. Use Forgot password and verify an email OTP.");
}
