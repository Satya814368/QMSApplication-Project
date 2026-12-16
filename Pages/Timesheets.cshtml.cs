using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
using QMSApplication.Data;
namespace QMSApplication.Pages;
public class TimesheetsModel : PageModel
{
    private readonly QMSPortalDbContext db;
    private PortalUser actor = null!;
    public TimesheetsModel(QMSPortalDbContext context) => db = context;
    public bool IsManager { get; private set; }
    public bool CanReview { get; private set; }
    public List<TimeEntry> Entries { get; private set; } = new();
    public List<PortalUser> Employees { get; private set; } = new();
    public bool CanReviewEntry(TimeEntry entry) => CanReview && (RoleName == "Admin" || entry.UserId != actor.Id) &&
        entry.Status == "Submitted" && entry.EndUtc.HasValue && Employees.Any(u => u.Id == entry.UserId);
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
        return entries.Where(e => visibleUsers.Contains(e.UserId));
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
    public async Task<IActionResult> OnGetAsync() => await Prepare() ?? Page();
    private async Task<IActionResult> Update(Func<Task<string?>> action)
    {
        var denied = await Prepare(); if (denied != null) return denied;
        var error = await action();
        TempData["TimeNotice"] = error ?? "Saved successfully.";
        return RedirectToPage();
    }
    private void Audit(TimeEntry entry, string action, string details = "") => db.TimeEntryAudits.Add(new TimeEntryAudit { EntryId = entry.Id, ActorId = actor.Id, Action = action, Details = details, AtUtc = DateTime.UtcNow });

    public static readonly Dictionary<string,string> Categories = new()
    {
        ["Work execution"]="Task", ["Work allocation"]="Task", ["Work review"]="Task",
        ["Work validation"]="Task", ["Technical resolution"]="Task",
        ["Project trainings"]="Training", ["Other trainings"]="Training",
        ["Meetings internal"]="Meeting", ["Meetings external"]="Meeting",
        ["Support-audit"]="Task", ["Support-assets"]="Task",
        ["Leave-casual"]="Task", ["Leave-sick"]="Task", ["Leave-maternity"]="Task"
    };
    public DateTime Today { get; } = Local(DateTime.UtcNow).Date;
    public DateTime Monday => Today.AddDays(-(((int)Today.DayOfWeek + 6) % 7));
    public IEnumerable<TimeEntry> Mine => Entries.Where(e => e.UserId == MyId);
    public bool Locked => !IsManager && Mine.Any(e => e.Status == "Submitted" &&
        Local(e.StartUtc).Date >= Monday.AddDays(-7) && Local(e.StartUtc).Date < Monday);
    public const string LockMessage = "Previous week’s timesheets are still awaiting approval. You can enter time once your manager approves or rejects all pending entries.";
    public int TodayMinutes(string kind) => Mine.Where(e => Local(e.StartUtc).Date == Today &&
        e.Status != "Rejected" && (e.Kind == "Task") == (kind == "Task")).Sum(e => e.WorkMinutes ?? 0);

    public Task<IActionResult> OnPostRecordAsync(string? category, string? description, DateTime day,
        int? hours, int? minutes, string? remarks, string? actionType) => Update(async () =>
    {
        if (Locked) return LockMessage;
        if (!ModelState.IsValid || category == null || !Categories.TryGetValue(category, out var kind)
            || actionType is not ("Save" or "Submit") || string.IsNullOrWhiteSpace(description)
            || description.Length > 120 || remarks?.Length > 500 || day.Year < 1000 || day.Date > Today
            || hours is null or < 0 or > 24 || minutes is null or < 0 or > 59)
            return "Check the category, description, date and duration.";
        int duration = hours.Value * 60 + minutes.Value;
        if (duration is < 1 or > 1440) return "Enter between one minute and 24 hours.";
        // A date-only record has a midnight IST anchor and no clock interval.
        var date = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), IndiaZone);
        var entry = new TimeEntry { UserId = MyId, CreatedById = MyId, CreatedUtc = DateTime.UtcNow,
            Category = category, Kind = kind, Description = description.Trim(), Remarks = remarks?.Trim(),
            StartUtc = date, EndUtc = date, WorkMinutes = duration, Status = actionType == "Save" ? "Draft" : "Submitted" };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.TimeEntries.Add(entry);
        await db.SaveChangesAsync();
        Audit(entry, actionType, category);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    });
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
        foreach(var e in rows) { var a = e.StartUtc > s ? e.StartUtc : s; var b = e.EndUtc!.Value < f ? e.EndUtc.Value : f; lines.Add(string.Join(",", Csv(e.User.Department?.Name), Csv(e.User.FullName), Csv(e.Category ?? e.Kind), Csv(e.Target?.TargetNumber.ToString() ?? e.Description), Csv(Local(a).ToString(e.Category == null ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd")), Csv(e.Category == null ? Local(b).ToString("yyyy-MM-dd HH:mm") : ""), (e.Category == null ? WorkMinutes(a,b) : e.WorkMinutes ?? 0).ToString(), Csv(e.Remarks))); }
        return File(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n",lines)), "text/csv", "Approved-work-report.csv");
    }
    public Task<IActionResult> OnPostMeetingAsync(long[] userIds, string kind, string? description, DateTime day, string start, string end) => Update(async () =>
    {
        if (!IsManager) return "Only Admin or Manager can add meetings.";
        if (!ModelState.IsValid || userIds == null || userIds.Length == 0) return "Select valid employees and session details.";
        var ids = userIds.Distinct().ToArray();
        if (await ScopedUsers().CountAsync(x => ids.Contains(x.Id)) != ids.Length) return "Employee is outside your scope.";
        if (kind is not ("Meeting" or "Training" or "Session")) return "Invalid session type.";
        if (!TimeSpan.TryParse(start, out var a) || !TimeSpan.TryParse(end, out var b) || a < TimeSpan.FromHours(9) || b > TimeSpan.FromHours(18) || b <= a || day.Date > Local(DateTime.UtcNow).Date) return "Invalid meeting date or office hours.";
        var localStart = day.Date.Add(a); var localEnd = day.Date.Add(b);
        var utcStart = TimeZoneInfo.ConvertTimeToUtc(localStart, IndiaZone); var utcEnd = TimeZoneInfo.ConvertTimeToUtc(localEnd, IndiaZone);
        var minutes = WorkMinutes(utcStart, utcEnd); if (minutes == 0) return "No working minutes in the selected period.";
        var conflicts = await db.TimeEntries.Where(x => ids.Contains(x.UserId) && x.Category == null && x.EndUtc != null && x.Status != "Rejected" && x.StartUtc < utcEnd && x.EndUtc > utcStart).Select(x => x.UserId).Distinct().ToListAsync();
        if (conflicts.Count > 0) return "Time overlaps an existing entry for: " + string.Join(", ", Employees.Where(u => conflicts.Contains(u.Id)).Select(u => u.FullName)) + ". No sessions were added. Select another time.";
        var entries = ids.Select(userId => new TimeEntry { UserId = userId, Kind = kind, Description = (description ?? "").Trim()[..Math.Min((description ?? "").Trim().Length, 120)], StartUtc = utcStart, EndUtc = utcEnd, WorkMinutes = minutes, CreatedUtc = DateTime.UtcNow, CreatedById = actor.Id, Status = "Submitted" }).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.TimeEntries.AddRange(entries); await db.SaveChangesAsync();
        foreach (var entry in entries) Audit(entry, "ManagerMeeting", "Recorded for review");
        await db.SaveChangesAsync(); await transaction.CommitAsync(); return null;
    });
    public Task<IActionResult> OnPostSubmitAsync(long entryId) => Update(async () =>
    {
        if (Locked) return LockMessage;
        var e = await db.TimeEntries.SingleOrDefaultAsync(x => x.Id == entryId && x.UserId == actor.Id && x.EndUtc != null && x.Status == "Draft");
        if (e == null) return "Only completed draft entries can be submitted.";
        e.Status = "Submitted"; Audit(e, "Submit"); await db.SaveChangesAsync(); return null;
    });
    public Task<IActionResult> OnPostReviewAsync(long entryId, bool approve, string? comment) => Update(async () =>
    {
        if (!CanReview) return "You do not have approval permission.";
        var e = await VisibleEntries().SingleOrDefaultAsync(x => x.Id == entryId && (RoleName == "Admin" || x.UserId != actor.Id) && x.Status == "Submitted" && x.EndUtc != null);
        if (e == null || !CanReviewEntry(e)) return "Timesheet not available for approval.";
        e.Status = approve ? "Approved" : "Rejected"; e.ReviewedUtc = DateTime.UtcNow; e.ReviewedById = actor.Id; e.ReviewComment = (comment ?? "")[..Math.Min((comment ?? "").Length, 500)];
        Audit(e, approve ? "Approve" : "Reject", e.ReviewComment); await db.SaveChangesAsync(); return null;
    });
}
