using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
using QMSApplication.Data;
namespace QMSApplication.Pages;
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class TimesheetsModel : PageModel
{
    private readonly QMSPortalDbContext db;
    private PortalUser actor = null!;
    public TimesheetsModel(QMSPortalDbContext context) => db = context;
    public bool IsManager { get; private set; }
    public bool CanReview { get; private set; }
    public List<TimeEntry> Entries { get; private set; } = new();
    public List<PortalUser> Employees { get; private set; } = new();
    public bool CanReviewEntry(TimeEntry entry) => CanReview && entry.EndUtc.HasValue &&
        (entry.UserId == MyId
            ? RoleName == "Manager" && entry.Status == "Submitted"
            : entry.Status is ("Submitted" or "Approved" or "Rejected") &&
              (RoleName == "Admin" || Employees.Any(u => u.Id == entry.UserId)));
    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }
    public string ActiveTab => RoleName == "Manager" && Tab is ("pending" or "history") ? Tab! : "mine";
    [BindProperty(SupportsGet = true)]
    public long? EditId { get; set; }
    public TimeEntry? EditingDraft => EditId.HasValue
        ? Mine.FirstOrDefault(e => e.Id == EditId && e.Status == "Draft") : null;
    public sealed record TaskChoice(string Key, string Description, long? TargetId);
    public List<TaskChoice> AssignedTasks { get; private set; } = new();
    private IQueryable<DeliverableTarget> PersonalTargets() =>
        db.DeliverableTargets.Where(t => t.AssignedUserId == actor.Id && !t.IsCancelled);
    private IQueryable<DeliverableTask> PersonalTasks() =>
        db.DeliverableTasks.Where(t => t.AssignedUserId == actor.Id);
    private static string TaskLabel(string? record, string? deliverable, string language, string? target = null)
    {
        var label = string.Join(" · ", new[] { record, language, target, deliverable }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return label.Length <= 120 ? label : label[..120];
    }
    private async Task LoadAssignedTasks()
    {
        var targets = await PersonalTargets().OrderBy(t => t.Task.Deliverable.RecordID).ThenBy(t => t.TargetNumber)
            .Select(t => new { t.Id, t.TaskId, t.TargetNumber, t.Task.Language,
                t.Task.Deliverable.RecordID, t.Task.Deliverable.DeliverableName }).ToListAsync();
        var tasks = await PersonalTasks().OrderBy(t => t.Deliverable.RecordID).ThenBy(t => t.Language)
            .Select(t => new { t.Id, t.Language, t.Deliverable.RecordID, t.Deliverable.DeliverableName }).ToListAsync();
        var withTargets = targets.Select(t => t.TaskId).ToHashSet();
        AssignedTasks = targets.Select(t => new TaskChoice($"target:{t.Id}",
                TaskLabel(t.RecordID, t.DeliverableName, t.Language, t.TargetNumber), t.Id))
            .Concat(tasks.Where(t => !withTargets.Contains(t.Id)).Select(t => new TaskChoice($"task:{t.Id}",
                TaskLabel(t.RecordID, t.DeliverableName, t.Language), null))).ToList();
    }
    public static bool IsPending(TimeEntry e) => e.EndUtc.HasValue && e.Status == "Submitted";
    public bool BlocksEntry(TimeEntry e) => IsPending(e) &&
        TeamSetupService.Role(e.User.Role) is ("User" or "Team Lead") &&
        WeekStart(Local(e.StartUtc)) < Monday;
    [BindProperty(SupportsGet = true)]
    public long? SelectedDepartment { get; set; }
    public long? EntryDepartment => RoleName == "Manager" ? actor.DepartmentId : SelectedDepartment;
    public IEnumerable<PortalUser> Recipients => Employees.Where(u => EntryDepartment.HasValue &&
        u.DepartmentId == EntryDepartment && u.Id != MyId && TeamSetupService.Role(u.Role) != "Guest");
    public string DepartmentLabel => Employees.FirstOrDefault(u => u.Id == MyId)?.Department?.Name ?? "Unassigned";
    public long MyId => actor.Id;
    public string RoleName => TeamSetupService.Role(actor.Role);
    public string? Notice => TempData["TimeNotice"] as string;
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), IndiaZone);
    private static readonly TimeZoneInfo IndiaZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
    private static int WorkMinutes(DateTime fromUtc, DateTime toUtc)
    {
        var from = Local(fromUtc); var to = Local(toUtc);
        if (to <= from) return 0;
        var minutes = 0;
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var a = new[] { (day.AddHours(9), day.AddHours(13)), (day.AddHours(14), day.AddHours(18)) };
            foreach (var (start, end) in a)
            {
                var overlap = Math.Min(to.Ticks, end.Ticks) - Math.Max(from.Ticks, start.Ticks);
                if (overlap > 0) minutes += (int)(overlap / TimeSpan.TicksPerMinute);
            }
        }
        return minutes;
    }
    private IQueryable<PortalUser> ScopedUsers()
    {
        var q = db.PortalUsers.Where(u => u.IsActive && u.IsApproved && u.Role.Trim().ToLower() != "guest");
        if (RoleName == "Admin") return q;
        if (RoleName == "Manager")
        {
            // Timesheets are scoped strictly to the manager's current department.
            return q.Where(u => actor.DepartmentId.HasValue && u.DepartmentId == actor.DepartmentId);
        }
        return q.Where(u => u.Id == actor.Id);
    }
    private IQueryable<TimeEntry> VisibleEntries()
    {
        var entries = db.TimeEntries.Where(e => e.EndUtc != null && (e.UserId == actor.Id || e.Status != "Draft"));
        if (RoleName == "Admin") return entries.Where(e => e.User.Role.Trim().ToLower() != "guest");
        if (!CanReview) return entries.Where(e => e.UserId == actor.Id);

        // Both task and session records follow the employee's current department.
        var visibleUsers = ScopedUsers().Select(u => u.Id);
        return entries.Where(e => e.UserId == actor.Id || visibleUsers.Contains(e.UserId));
    }
    private async Task<IActionResult?> Prepare()
    {
        var found = await new AccessService(db).Current(HttpContext);
        if (found == null) return RedirectToPage("/Login");
        actor = found;
        if (RoleName == "Guest") return RedirectToPage("/AccessDenied");
        IsManager = RoleName is "Admin" or "Manager";
        CanReview = IsManager;
        Employees = await ScopedUsers().AsNoTracking().Include(x => x.Department).OrderBy(x => x.FullName).ToListAsync();
        Entries = await VisibleEntries().AsNoTracking().Include(x => x.User).ThenInclude(x => x.Department).Include(x => x.Target).ThenInclude(x => x!.Task)
            .Include(x => x.Target).ThenInclude(x => x!.Steps)
            .OrderBy(x => x.EndUtc != null).ThenByDescending(x => x.StartUtc).ToListAsync();
        return null;
    }
    public async Task<IActionResult> OnGetAsync()
    {
        var denied = await Prepare();
        if (denied != null) return denied;
        if (RoleName == "Manager" && EditingDraft != null) Tab = "mine";
        if (ActiveTab == "mine") await LoadAssignedTasks();
        return Page();
    }
    private async Task<IActionResult> Update(Func<Task<string?>> action, string? doneTab = null, long? editOnError = null)
    {
        var denied = await Prepare(); if (denied != null) return denied;
        string? error;
        try { error = await action(); }
        catch (DbUpdateConcurrencyException) { error = "This entry has already changed. Check its latest status."; }
        TempData["TimeNotice"] = error ?? "Saved successfully.";
        return RedirectToPage(new { tab = doneTab ?? ActiveTab, editId = error == null ? null : editOnError, selectedDepartment = SelectedDepartment });
    }
    private void Audit(TimeEntry entry, string action, string details = "") => db.TimeEntryAudits.Add(new TimeEntryAudit { EntryId = entry.Id, ActorId = actor.Id, Action = action, Details = details, AtUtc = DateTime.UtcNow });

    public static readonly Dictionary<string,string> Categories = new()
    {
        ["Work execution"]="Task", ["Work allocation"]="Task", ["Work review"]="Task",
        ["Work validation"]="Task", ["Technical resolution"]="Task",
        ["Project trainings"]="Training", ["Other trainings"]="Training",
        ["Session"]="Session", ["Meetings internal"]="Meeting", ["Meetings external"]="Meeting",
        ["Support-audit"]="Task", ["Support-assets"]="Task",
        ["Leave-casual"]="Task", ["Leave-sick"]="Task", ["Leave-maternity"]="Task"
    };
    public static bool IsLeave(string? category) => category?.StartsWith("Leave-", StringComparison.Ordinal) == true;
    public const string RemarksRequired = "Enter remarks for entries over 2 hours.";
    public static bool NeedsRemarks(string? category, int? minutes) => !IsLeave(category) && minutes > 120;
    public DateTime Today { get; } = Local(DateTime.UtcNow).Date;
    public static DateTime WeekStart(DateTime localDate) =>
        localDate.Date.AddDays(-(((int)localDate.DayOfWeek + 6) % 7));

    public DateTime Monday => WeekStart(Today);
    public static DateTime WeekEnd(DateTime monday, IEnumerable<TimeEntry> entries) =>
        monday.AddDays(entries.Any(e => {
            var day = Local(e.StartUtc).Date;
            return day >= monday.AddDays(5) && day < monday.AddDays(7);
        }) ? 6 : 4);
    public DateTime CurrentWorkWeekEnd => WeekEnd(Monday, Mine.Where(e => e.Status != "Draft"));
    public DateTime ReportWeekEnd => WeekEnd(Monday, Entries);
    public DateTime ReportWeekEndFor(long userId) => WeekEnd(Monday, Entries.Where(e => e.UserId == userId));
    public IEnumerable<TimeEntry> Mine => Entries.Where(e => e.UserId == MyId);
    public bool Locked => !IsManager && Mine.Any(BlocksEntry);
    public const string LockMessage = "An earlier workweek has timesheets awaiting approval. You can enter new time once your Manager or Admin reviews those entries.";
    private Task<bool> HasPendingEarlierWeekAsync()
    {
        var cutoffUtc = TimeZoneInfo.ConvertTimeToUtc(Monday, IndiaZone);
        return db.TimeEntries.AnyAsync(e => e.UserId == actor.Id && e.EndUtc.HasValue &&
            e.Status == "Submitted" && e.StartUtc < cutoffUtc);
    }
    public int TodayMinutes(string kind) => Mine.Where(e => Local(e.StartUtc).Date == Today &&
        e.Status != "Rejected" && (e.Kind == "Task") == (kind == "Task")).Sum(e => e.WorkMinutes ?? 0);

    public Task<IActionResult> OnPostRecordAsync(string? category, string? description, DateTime day,
        int? hours, int? minutes, string? remarks, string? actionType, string? start = null, string? end = null,
        long? entryId = null, string? taskChoice = null) => Update(async () =>
    {
        if (Locked && !entryId.HasValue) return LockMessage;
        if (!ModelState.IsValid || category == null || !Categories.TryGetValue(category, out var kind)
            || actionType is not ("Save" or "Submit") || string.IsNullOrWhiteSpace(description)
            || description.Length > 120 || remarks?.Length > 500 || day.Year < 1001 || day.Date > Today)
            return "Check the category, description and date.";
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (!IsManager && !entryId.HasValue && await HasPendingEarlierWeekAsync())
            return LockMessage;
        var entry = entryId.HasValue ? await OwnDraft(entryId.Value) : null;
        if (entryId.HasValue && entry == null) return "Only your own draft timesheets can be edited.";
        long? targetId = null;
        if (kind == "Task" && !IsLeave(category) && !string.IsNullOrEmpty(taskChoice))
        {
            var parts = taskChoice.Split(':', 2);
            if (parts.Length != 2 || !long.TryParse(parts[1], out var selected))
                return "Select one of your assigned tasks.";
            if (parts[0] == "target")
            {
                if (!await PersonalTargets().AnyAsync(t => t.Id == selected)) return "Select one of your assigned tasks.";
                targetId = selected;
            }
            else if (parts[0] != "task" || !await PersonalTasks().AnyAsync(t => t.Id == selected))
                return "Select one of your assigned tasks.";
        }
        else if (kind == "Task" && !IsLeave(category) && entry != null && entry.Description == description.Trim())
            targetId = entry.TargetId;

        var date = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), IndiaZone);
        var finish = date;
        int duration;
        if (IsLeave(category)) duration = 0;
        else if (kind == "Task")
        {
            if (hours is null or < 0 or > 24 || minutes is null or < 0 or > 59)
                return "Check the number of hours and minutes.";
            duration = hours.Value * 60 + minutes.Value;
            if (duration is < 1 or > 1440) return "Enter between one minute and 24 hours.";
        }
        else
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            if (!TimeOnly.TryParseExact(start, "HH:mm", culture, System.Globalization.DateTimeStyles.None, out var fromTime)
                || !TimeOnly.TryParseExact(end, "HH:mm", culture, System.Globalization.DateTimeStyles.None, out var toTime)
                || toTime <= fromTime)
                return "Enter a start time and a later end time on the same day (IST).";
            finish = date.Add(toTime.ToTimeSpan());
            date = date.Add(fromTime.ToTimeSpan());
            duration = (int)(finish - date).TotalMinutes;
            if (await db.TimeEntries.AnyAsync(e => e.UserId == actor.Id && (!entryId.HasValue || e.Id != entryId.Value) &&
                e.Status != "Rejected" && e.EndUtc > e.StartUtc && e.StartUtc < finish && e.EndUtc > date))
                return "This time overlaps another timed entry. Check your drafts and submitted times.";
        }
        if (NeedsRemarks(category, duration) && string.IsNullOrWhiteSpace(remarks)) return RemarksRequired;
        var isNew = entry == null;
        entry ??= new TimeEntry { UserId = MyId, CreatedById = MyId, CreatedUtc = DateTime.UtcNow };
        entry.Category = category; entry.Kind = kind; entry.Description = description.Trim();
        entry.Remarks = remarks?.Trim(); entry.TargetId = targetId;
        entry.StartUtc = date; entry.EndUtc = finish; entry.WorkMinutes = duration;
        entry.Status = actionType == "Save" ? "Draft" : "Submitted";
        if (isNew)
        {
            db.TimeEntries.Add(entry);
            await db.SaveChangesAsync();
        }
        Audit(entry, !isNew && actionType == "Save" ? "Edit draft" : actionType, category);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    }, "mine", entryId);
    public async Task<IActionResult> OnGetWorkReportAsync(DateTime from, DateTime to, long? employeeId, string? kind)
    {
        var denied = await Prepare(); if (denied != null) return denied;
        if (!CanReview) return Forbid();
        if (!ModelState.IsValid || from == default || to < from || to.Date >= DateTime.MaxValue.Date) return BadRequest("Invalid date range.");
        if (employeeId.HasValue && !Employees.Any(u => u.Id == employeeId)) return Forbid();
        var s = TimeZoneInfo.ConvertTimeToUtc(from.Date, IndiaZone); var f = TimeZoneInfo.ConvertTimeToUtc(to.Date.AddDays(1), IndiaZone);
        var rows = Entries.Where(e => e.Status == "Approved" && e.EndUtc.HasValue && e.StartUtc < f && (e.Category != null ? e.StartUtc >= s : e.EndUtc > s) && (!employeeId.HasValue || e.UserId == employeeId) && (string.IsNullOrEmpty(kind) || e.Kind == kind));
        string Csv(string? value) { var x = value ?? ""; if (x.Length > 0 && "=+-@\t\r".Contains(x[0])) x = "'" + x; return "\"" + x.Replace("\"", "\"\"") + "\""; }
        var lines = new List<string> { "Department,Employee,Activity,Task or description,Start or date IST,End IST,Approved minutes,Remarks" };
        foreach(var e in rows) { var a = e.StartUtc > s ? e.StartUtc : s; var b = e.EndUtc!.Value < f ? e.EndUtc.Value : f; lines.Add(string.Join(",", Csv(e.User.Department?.Name), Csv(e.User.FullName), Csv(e.Category ?? e.Kind), Csv(e.Target?.TargetNumber.ToString() ?? e.Description), Csv(Local(a).ToString(e.EndUtc != e.StartUtc ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd")), Csv(e.EndUtc != e.StartUtc ? Local(b).ToString("yyyy-MM-dd HH:mm") : ""), (e.Category == null ? WorkMinutes(a,b) : e.WorkMinutes ?? 0).ToString(), Csv(e.Remarks))); }
        return File(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n",lines)), "text/csv", "Approved-work-report.csv");
    }
    public Task<IActionResult> OnPostMeetingAsync(long? departmentId, long[]? userIds, string? kind,
        string? description, DateTime day, string? start, string? end, string? remarks) => Update(async () =>
    {
        if (!CanReview) return "Only Managers and Admins can enter group time.";
        if (!ModelState.IsValid || !departmentId.HasValue || userIds == null || userIds.Length == 0)
            return "Select a department and at least one employee.";
        if (RoleName == "Manager" && actor.DepartmentId != departmentId)
            return "Select employees in your own department.";
        if (kind is not ("Meeting" or "Training" or "Session") || string.IsNullOrWhiteSpace(description)
            || description.Length > 120 || remarks?.Length > 500 || day.Year < 1001 || day.Date > Today)
            return "Check the activity, date, description and remarks.";
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!TimeOnly.TryParseExact(start, "HH:mm", culture, System.Globalization.DateTimeStyles.None, out var a)
            || !TimeOnly.TryParseExact(end, "HH:mm", culture, System.Globalization.DateTimeStyles.None, out var b) || b <= a)
            return "Choose an end time after the start time on the same day.";
        var from = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified).Add(a.ToTimeSpan()), IndiaZone);
        var to = from.Add(b - a);
        if (NeedsRemarks(kind, (int)(to - from).TotalMinutes) && string.IsNullOrWhiteSpace(remarks))
            return RemarksRequired;
        var ids = userIds.Distinct().OrderBy(id => id).ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var people = await ScopedUsers().AsNoTracking().Where(u => u.DepartmentId == departmentId &&
            u.Id != actor.Id && ids.Contains(u.Id)).ToListAsync();
        if (people.Count != ids.Length || people.Any(u => TeamSetupService.Role(u.Role) == "Guest"))
            return "Some employees are outside the selected department or unavailable. No records were added.";
        var conflicts = await db.TimeEntries.Where(e => ids.Contains(e.UserId) && e.Status != "Rejected" &&
            e.EndUtc > e.StartUtc && e.StartUtc < to && e.EndUtc > from).Select(e => e.UserId).Distinct().ToListAsync();
        if (conflicts.Count > 0)
            return "No records added. Overlapping times for " + string.Join(", ", people.Where(u => conflicts.Contains(u.Id)).Select(u => u.FullName)) + ".";
        var rows = ids.Select(id => new TimeEntry {
            UserId = id, CreatedById = MyId, CreatedUtc = DateTime.UtcNow, Status = "Submitted",
            Kind = kind, Category = kind, Description = description.Trim(), Remarks = remarks?.Trim(),
            StartUtc = from, EndUtc = to, WorkMinutes = (int)(to - from).TotalMinutes
        }).ToList();
        db.TimeEntries.AddRange(rows);
        await db.SaveChangesAsync();
        foreach (var row in rows) Audit(row, "ManagerMeeting", $"Submitted for employee {row.UserId}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    });

    private Task<TimeEntry?> OwnDraft(long id) => db.TimeEntries.SingleOrDefaultAsync(x =>
        x.Id == id && x.UserId == actor.Id && x.EndUtc != null && x.Status == "Draft");

    public Task<IActionResult> OnPostSubmitAsync(long entryId) => Update(async () =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var e = await OwnDraft(entryId);
        if (e == null) return "Only completed draft entries can be submitted.";
        if (NeedsRemarks(e.Category, e.WorkMinutes) && string.IsNullOrWhiteSpace(e.Remarks))
            return RemarksRequired;
        e.Status = "Submitted"; Audit(e, "Submit"); await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    }, "mine", entryId);

    public Task<IActionResult> OnPostDeleteDraftAsync(long entryId) => Update(async () =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var entry = await OwnDraft(entryId);
        if (entry == null) return "Only your own draft timesheets can be deleted.";
        Audit(entry, "Delete draft", entry.Category ?? entry.Kind);
        db.TimeEntries.Remove(entry);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    }, "mine");
    public Task<IActionResult> OnPostReviewAsync(long entryId, bool? approve, string? comment, string? expectedStatus = null) => Update(async () =>
    {
        if (!CanReview) return "You do not have approval permission.";
        if (!ModelState.IsValid || approve == null || comment?.Length > 500)
            return "Select Approve or Reject and keep comments within 500 characters.";
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var e = await VisibleEntries().SingleOrDefaultAsync(x => x.Id == entryId && x.EndUtc != null);
        if (e == null || !CanReviewEntry(e)) return "Timesheet not available for review.";
        var selfApproval = e.UserId == MyId;
        if (selfApproval && !approve.Value) return "You can only approve your own submitted timesheet.";
        if (RoleName == "Manager" && !selfApproval && !await ScopedUsers().AnyAsync(u => u.Id == e.UserId))
            return "Timesheet not available for review.";
        var before = e.Status;
        var after = approve.Value ? "Approved" : "Rejected";
        if (before != (expectedStatus ?? "Submitted")) return "The decision changed. Refresh and try again.";
        if (before == after) return "This timesheet already has that decision.";
        if (before != "Submitted" && string.IsNullOrWhiteSpace(comment)) return "Enter a reason to change a decision.";
        if (before == "Rejected" && after == "Approved" && e.EndUtc > e.StartUtc &&
            await db.TimeEntries.AnyAsync(other => other.UserId == e.UserId && other.Id != e.Id &&
                other.Status != "Rejected" && other.EndUtc > other.StartUtc &&
                other.StartUtc < e.EndUtc && other.EndUtc > e.StartUtc))
            return "This entry overlaps another time entry. Resolve the overlap before approving it.";
        var details = System.Text.Json.JsonSerializer.Serialize(new {
            Before = before, After = after, PreviousReviewerId = e.ReviewedById, PreviousReviewedUtc = e.ReviewedUtc,
            PreviousComment = e.ReviewComment, Reason = comment?.Trim()
        });
        // Keep full notes in the entry; the audit column is limited to 1000 characters.
        var auditDetails = details.Length <= 1000 ? details :
            $"{before} → {after}. Previous reviewer: {e.ReviewedById}; reviewed UTC: {e.ReviewedUtc:O}. Reason: {comment?.Trim()}";
        e.Status = after; e.ReviewedUtc = DateTime.UtcNow; e.ReviewedById = actor.Id; e.ReviewComment = comment?.Trim();
        Audit(e, selfApproval ? "Self approve" : before == "Submitted" ? (approve.Value ? "Approve" : "Reject") : "Change decision", auditDetails);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    });
}
