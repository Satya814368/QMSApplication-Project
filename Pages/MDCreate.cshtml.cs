using QMSApplication.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Data;
using System.ComponentModel.DataAnnotations;
using System.Data;

namespace QMSApplication.Pages;

public class MDCreateModel : PageModel
{
    private readonly QMSPortalDbContext _db;
    public MDCreateModel(QMSPortalDbContext db) => _db = db;
    [BindProperty(SupportsGet = true)] public InputModel Input { get; set; } = new();
    [BindProperty] public string? TasksJson { get; set; } = "[]";
    public bool ShowTasks { get; set; }
    private PortalUser? _actor;
    public List<Department> AvailableDepartments { get; set; } = new();
    public List<PortalUser> ActiveUsers { get; set; } = new();

    public class InputModel
    {
        [Required] public long? OwningDepartmentId { get; set; }
        [Required, StringLength(200)] public string MilestoneName { get; set; } = "";
        [Required, StringLength(120)] public string DepartmentName { get; set; } = "";
        [Required, StringLength(200)] public string DeliverableName { get; set; } = "";
        [Required] public string DeliverableType { get; set; } = "";
        [Required] public DateOnly? MilestoneTargetDate { get; set; }
        [Required] public DateOnly? DeliverableTargetDate { get; set; }
        [Required] public string AssignedTo { get; set; } = "";
        [StringLength(4000)] public string? Remarks { get; set; }
    }

    private async Task<IActionResult?> AccessCheckAsync()
    {
        _actor = await new QMSApplication.Security.AccessService(_db).Current(HttpContext);
        return _actor == null ? RedirectToPage("/Login") : !QMSApplication.Security.AccessService.CanCreate(_actor) ? RedirectToPage("/AccessDenied") : null;
    }
    private async Task LoadUsersAsync()
    {
        var access = new QMSApplication.Security.AccessService(_db);
        AvailableDepartments = await access.WorkDepartments(_actor!).OrderBy(x => x.Name).ToListAsync();
        if (!Input.OwningDepartmentId.HasValue && AvailableDepartments.Count == 1) Input.OwningDepartmentId = AvailableDepartments[0].Id;
        Input.DepartmentName = AvailableDepartments.FirstOrDefault(d => d.Id == Input.OwningDepartmentId)?.Name ?? "";
        ActiveUsers = Input.OwningDepartmentId.HasValue && AvailableDepartments.Any(x => x.Id == Input.OwningDepartmentId) ? await access.Roster(_actor!, Input.OwningDepartmentId.Value).OrderBy(x => x.FullName).ToListAsync() : new();
    }

    private void ValidateDetails()
    {
        if (!AvailableDepartments.Any(x => x.Id == Input.OwningDepartmentId)) ModelState.AddModelError("Input.OwningDepartmentId", "Choose an authorized department.");
        if (!Input.MilestoneTargetDate.HasValue)
            ModelState.AddModelError("Input.MilestoneTargetDate", "Milestone Target Date is required.");
        if (!Input.DeliverableTargetDate.HasValue)
            ModelState.AddModelError("Input.DeliverableTargetDate", "Deliverable Target Date is required.");
        if (!AvailableDepartments.Any(d => d.Id == Input.OwningDepartmentId && d.Name == Input.DepartmentName))
            ModelState.AddModelError("Input.DepartmentName", "Reload the selected department.");
        if (!new[] { "UGs", "Clarification Doc", "Data Sheets", "Other" }.Contains(Input.DeliverableType))
            ModelState.AddModelError("Input.DeliverableType", "Select a valid deliverable type.");
        if (!ActiveUsers.Any(x => x.Username == Input.AssignedTo))
            ModelState.AddModelError("Input.AssignedTo", "Select an active registered member.");
        if (string.IsNullOrWhiteSpace(Input.MilestoneName) || string.IsNullOrWhiteSpace(Input.DeliverableName))
            ModelState.AddModelError("", "Milestone and deliverable names are required.");
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var denied = await AccessCheckAsync(); if (denied != null) return denied;
        await LoadUsersAsync(); ModelState.Clear(); return Page();
    }

    public async Task<IActionResult> OnPostNextAsync()
    {
        var denied = await AccessCheckAsync(); if (denied != null) return denied;
        await LoadUsersAsync(); ValidateDetails();
        ShowTasks = ModelState.IsValid;
        return Page();
    }

    public async Task<IActionResult> OnPostBackAsync()
    {
        var denied = await AccessCheckAsync(); if (denied != null) return denied;
        await LoadUsersAsync(); return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var denied = await AccessCheckAsync(); if (denied != null) return denied;
        await LoadUsersAsync(); ValidateDetails();
        if (!ModelState.IsValid) return Page();
        ShowTasks = true;
        var username = HttpContext.Session.GetString("Username")!;
        var result = await LanguageTaskFactory.BuildAsync(_db, TasksJson, username);
        if (result.Error != null) { ModelState.AddModelError("", result.Error); return Page(); }

        // Serializable creation protects the legacy max+1 record-code allocator here.
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (!Input.OwningDepartmentId.HasValue || !await new QMSApplication.Security.AccessService(_db).ValidAssignments(_actor!, Input.OwningDepartmentId.Value, Input.AssignedTo, result.Tasks))
        { ModelState.AddModelError("", "All assignments must be active, approved members of the selected department."); return Page(); }
        try
        {
            var ids = await _db.MDRecords.Select(r => r.RecordID).ToListAsync();
            int maxNumber = ids.Select(id => id.StartsWith("MD-") && int.TryParse(id[3..], out var n) ? n : 0)
                .DefaultIfEmpty(0).Max();
            var sns = await _db.MDRecords.Select(r => r.SNo).ToListAsync();
            var nextSNo = sns.Select(s => int.TryParse(s, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            var entity = new MDEntity
            {
                OwningDepartmentId = Input.OwningDepartmentId,
                RecordID = $"MD-{maxNumber + 1:D4}", SNo = nextSNo.ToString(),
                DepartmentName = Input.DepartmentName, MilestoneName = Input.MilestoneName.Trim(),
                DeliverableName = Input.DeliverableName.Trim(), DeliverableType = Input.DeliverableType,
                MilestoneTargetDate = Input.MilestoneTargetDate, DeliverableTargetDate = Input.DeliverableTargetDate,
                MilestoneTargetDateSource = Input.MilestoneTargetDate?.ToString("dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture),
                DeliverableTargetDateSource = Input.DeliverableTargetDate?.ToString("dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture),
                AssignedTo = Input.AssignedTo, Status = "Not Started", ScheduleDeviation = "No",
                DeliverableActivity = "N/A", DeviationReason = "N/A", Remarks = Input.Remarks,
                CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
                CreatedBy = username, UpdatedBy = username
            };
            _db.MDRecords.Add(entity);
            foreach (var task in result.Tasks) { task.Deliverable = entity; _db.DeliverableTasks.Add(task); }
            _db.MDAuditLogs.Add(new MDAuditLog
            {
                TimestampUtc = DateTime.UtcNow, Username = username, RecordCode = entity.RecordID,
                Action = "Create", ChangedField = "Deliverable and language tasks",
                NewValue = System.Text.Json.JsonSerializer.Serialize(new
                {
                    entity.DeliverableName,
                    Tasks = result.Tasks.Select(t => new { t.Language, t.AssignedUserId, Targets = t.Targets.Select(x => x.TargetNumber) })
                })
            });
            await _db.SaveChangesAsync(); await transaction.CommitAsync();
            TempData["SuccessMessage"] = $"Deliverable {entity.RecordID} and {result.Tasks.Count} language tasks saved.";
            var sender = HttpContext.RequestServices.GetService<TaskAssignmentEmailSender>();
            if (sender != null) TempData["SuccessMessage"] = (string)TempData["SuccessMessage"]! + await sender.SendAsync(entity, result.Tasks.SelectMany(t => t.Targets.Select(x => (x.AssignedUserId, t.Language, x.TargetNumber))), ActiveUsers, _actor!);
            return RedirectToPage("/MDTasks", new { id = entity.Id });
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync();
            ModelState.AddModelError("", "Unable to save. No deliverable or tasks were saved. Please try again.");
            return Page();
        }
    }
}
