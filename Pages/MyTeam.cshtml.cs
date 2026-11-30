using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Data;
using QMSApplication.Models;

namespace QMSApplication.Pages;

public class MyTeamModel : PageModel
{
    private readonly QMSPortalDbContext _db;
    private readonly TeamSetupService _setup;
    private PortalUser? _actor;
    public MyTeamModel(QMSPortalDbContext db, TeamSetupService setup) { _db = db; _setup = setup; }
    public bool CanCreateTeam => TeamSetupService.Role(_actor?.Role) is "Admin" or "Manager";
    public bool CanSetLeadership(long teamId) => CanCreateTeam && CanManagePeople(teamId);
    public bool CanManagePeople(long teamId) => _peopleTeamIds.Contains(teamId);
    public bool CanManageAnyPeople => _peopleTeamIds.Count > 0;
    public bool CanTransferFrom(long? teamId) => !teamId.HasValue ||
        TeamSetupService.Role(_actor?.Role) != "Manager" || CanManagePeople(teamId.Value);
    private HashSet<long> _peopleTeamIds = new();
    private HashSet<long> _teamDeletionScope = new();
    private HashSet<long> _teamsWithWork = new();
    public bool CanDeleteTeam(long teamId) => _teamDeletionScope.Contains(teamId);
    public bool TeamHasWork(long teamId) => _teamsWithWork.Contains(teamId);
    public long? DeletingTeamId { get; private set; }
    public List<Department> Departments { get; private set; } = new();
    public bool IsAdmin => TeamSetupService.Role(_actor?.Role) == "Admin";
    public List<Team> Teams { get; private set; } = new();
    public List<PortalUser> Users { get; private set; } = new();
    public List<TeamManager> Managers { get; private set; } = new();
    public Dictionary<long, long> Memberships { get; private set; } = new();
    public Dictionary<long, string> TeamNames { get; private set; } = new();
    public Dictionary<long, List<PortalUser>> TeamMembers { get; private set; } = new();
    public List<TeamAuditEvent> Audits { get; private set; } = new();
    public string UserName(long id) => Users.FirstOrDefault(x => x.Id == id)?.FullName ?? $"Inactive / unavailable #{id}";
    private async Task<IActionResult?> Authorize()
    {
        _actor = await new QMSApplication.Security.AccessService(_db).Current(HttpContext);
        if (_actor == null || !new[] { "Admin", "Manager", "Team Lead" }.Contains(TeamSetupService.Role(_actor.Role)))
            return RedirectToPage("/AccessDenied");
        return null;
    }
    private async Task Load()
    {
        Teams = await _setup.ManagedTeams(_actor!).AsNoTracking().Include(t => t.Department).OrderBy(x => x.Name).ToListAsync();
        _peopleTeamIds = (await _setup.PeopleManagementTeams(_actor!).Select(x => x.Id).ToListAsync()).ToHashSet();
        var ids = Teams.Select(x => x.Id).ToList();
        var deletable = await _setup.TeamDeletionScope(_actor!).Select(t => t.Id).ToListAsync();
        _teamDeletionScope = deletable.ToHashSet();
        if (deletable.Count > 0)
        {
            _teamsWithWork = (await _db.MDRecords.AsNoTracking()
                .Where(r => r.TeamId.HasValue && deletable.Contains(r.TeamId.Value)).Select(r => r.TeamId!.Value)
                .Union(_db.RiskIssues.AsNoTracking().Where(r => deletable.Contains(r.TeamId)).Select(r => r.TeamId))
                .ToListAsync()).ToHashSet();
        }
        TeamNames = await _db.Teams.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name);
        Managers = await _db.TeamManagers.AsNoTracking().Where(x => ids.Contains(x.TeamId)).ToListAsync();
        Memberships = await _db.TeamMemberships.AsNoTracking()
            .ToDictionaryAsync(x => x.UserId, x => x.TeamId);
        Users = await _db.PortalUsers.AsNoTracking()
            .Where(x => x.IsActive && x.IsApproved)
            .OrderBy(x => x.FullName)
            .Select(x => new PortalUser { Id = x.Id, Username = x.Username, FullName = x.FullName, Role = x.Role })
            .ToListAsync();
        TeamMembers = Teams.ToDictionary(team => team.Id,
            team => Users.Where(user => Memberships.TryGetValue(user.Id, out var memberTeamId) && memberTeamId == team.Id).ToList());
        if (IsAdmin) Departments = await _db.Departments.AsNoTracking().OrderBy(x => x.Name).ToListAsync();
        if (IsAdmin)
        {
            Audits = await _db.TeamAuditEvents.AsNoTracking().OrderByDescending(x => x.Id).Take(50).ToListAsync();
        }
    }
    public async Task<IActionResult> OnGetAsync()
    { var denied = await Authorize(); if (denied != null) return denied; await Load(); return Page(); }
    private async Task<IActionResult> Change(Func<Task<string?>> change, string success = "Change saved.")
    {
        var denied = await Authorize(); if (denied != null) return denied;
        if (!ModelState.IsValid) { await Load(); return Page(); }
        var error = await change();
        if (error != null) { ModelState.AddModelError("", error); await Load(); return Page(); }
        TempData["TeamSuccess"] = success;
        return RedirectToPage();
    }
    public Task<IActionResult> OnPostDeleteTeamAsync(long teamId, Guid version, string? confirmation, string? reason)
    {
        DeletingTeamId = teamId;
        return Change(() => _setup.DeleteTeam(_actor!.Username, teamId, version, confirmation ?? "", reason ?? ""),
            "Team deleted. User accounts and audit history were kept.");
    }

    public Task<IActionResult> OnPostCreateAsync(string? teamName, long? departmentId) => Change(() => _setup.Create(_actor!.Username, teamName ?? "", departmentId));
    public Task<IActionResult> OnPostDepartmentAsync(long teamId, long? departmentId, Guid version) => Change(() => _setup.SetDepartment(_actor!.Username, teamId, departmentId, version));
    public Task<IActionResult> OnPostLeadAsync(long teamId, long? leadId, Guid version) => Change(() => _setup.SetLead(_actor!.Username, teamId, leadId, version));
    public Task<IActionResult> OnPostManagerAsync(long teamId, long managerId, bool remove, Guid version) => Change(() => _setup.SetManager(_actor!.Username, teamId, managerId, remove, version));
    public Task<IActionResult> OnPostMemberAsync(long memberId, long destinationId, long? expectedSourceId, string? reason) => Change(() => _setup.MoveMember(_actor!.Username, memberId, destinationId, expectedSourceId, reason));
    public Task<IActionResult> OnPostRemoveAsync(long memberId, long expectedTeamId, string? reason) => Change(() => _setup.RemoveMember(_actor!.Username, memberId, expectedTeamId, reason));
}
