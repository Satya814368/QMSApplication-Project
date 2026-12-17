using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;

namespace QMSApplication.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ReportsModel(QMSPortalDbContext db) : PageModel
{
    public sealed record Person(long Id, string Username, string Name);
    public sealed record LeadOption(long Id, string Name);
    public sealed record Entry(long Id, long EmployeeId, string Employee, string Category, string Description,
        DateTime Date, DateTime? Start, DateTime? End, int? Minutes, string Status, string Remarks);
    public sealed record MilestoneReport(long Id, string RecordId, string Milestone, List<Person> AssignedUsers, List<Entry> Entries);
    public sealed record MeetingReport(long EmployeeId, string Employee, List<Entry> Entries)
    {
        public IEnumerable<string> Categories => Entries.Select(e => e.Category).Distinct().OrderBy(x => x);
    }
    private sealed record ExportRow(string RecordId, string Milestone, Entry Entry);

    public bool IsManager { get; private set; }
    public string DepartmentName { get; private set; } = "";
    public string? Notice { get; private set; }
    public long? LeadId { get; private set; }
    public long? EmployeeId { get; private set; }
    public List<LeadOption> Leads { get; private set; } = new();
    public List<Person> Employees { get; private set; } = new();
    public List<MilestoneReport> Milestones { get; private set; } = new();
    public List<MeetingReport> Meetings { get; private set; } = new();
    public DateTime Today => TimesheetsModel.Local(DateTime.UtcNow).Date;
    public long MilestoneMinutes => Milestones.Sum(r => Total(r.Entries));
    public long MeetingMinutes => Meetings.Sum(r => Total(r.Entries));
    public int MilestoneCount => Milestones.Sum(r => r.Entries.Count);
    public int MeetingCount => Meetings.Sum(r => r.Entries.Count);

    public static long Total(IEnumerable<Entry> entries) => entries.Sum(e => (long)(e.Minutes ?? 0));
    public static string Duration(long minutes) => $"{minutes / 60}h {minutes % 60}m";
    public static string Duration(int? minutes) => minutes.HasValue ? Duration((long)minutes.Value) : "—";
    private static string Name(PortalUser user) => string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName;
    private static string Category(TimeEntry entry)
    {
        // Timers and older generic entries did not necessarily store the current dropdown category.
        // Do not invent a more specific category (e.g. internal/external or project/other).
        if (entry.Category is string c && TimesheetsModel.Categories.ContainsKey(c)) return c;
        if (entry.TargetId.HasValue && string.IsNullOrWhiteSpace(entry.Category) && entry.Kind == "Task")
            return "Work execution";
        var stored = string.IsNullOrWhiteSpace(entry.Category) ? entry.Kind : entry.Category;
        return string.IsNullOrWhiteSpace(stored) ? "Unspecified (legacy)" : stored + " (legacy)";
    }

    public async Task<IActionResult> OnGetAsync(long? leadId = null, long? employeeId = null)
    {
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor == null) return RedirectToPage("/Login");
        var role = AccessService.Role(actor);
        if (role is not ("Admin" or "Manager")) return RedirectToPage("/AccessDenied");
        IsManager = role == "Manager";
        if (!IsManager) return Page(); // The existing Admin “coming soon” page is unchanged.
        if (!ModelState.IsValid) return BadRequest("Invalid report filters.");
        return await LoadAsync(actor, leadId, employeeId) ?? Page();
    }

    private async Task<IActionResult?> LoadAsync(PortalUser actor, long? leadId, long? employeeId)
    {
        // Derive scope from the authenticated account, never from a request department ID.
        Notice = null;
        DepartmentName = "";
        Leads.Clear(); Employees.Clear(); Milestones.Clear(); Meetings.Clear();
        LeadId = leadId;
        EmployeeId = employeeId;
        if (!actor.DepartmentId.HasValue)
        {
            Notice = "No department is assigned to your Manager account. Contact Admin.";
            return leadId.HasValue || employeeId.HasValue ? StatusCode(403) : null;
        }
        var departmentId = actor.DepartmentId.Value;
        var department = await db.Departments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == departmentId);
        if (department == null)
        {
            Notice = "Your assigned department is unavailable. Contact Admin.";
            return leadId.HasValue || employeeId.HasValue ? StatusCode(403) : null;
        }
        DepartmentName = department.Name;

        // Match the Timesheets module's active/approved, non-Guest department scope.
        var users = await db.PortalUsers.AsNoTracking()
            .Where(u => u.DepartmentId == departmentId && u.IsActive && u.IsApproved &&
                u.Role.Trim().ToLower() != "guest")
            .ToListAsync();
        users = users.Where(AccessService.KnownRole).ToList();
        var people = users.ToDictionary(u => u.Id, u => new Person(u.Id, u.Username, Name(u)));
        var teams = await db.Teams.AsNoTracking().Where(t => t.DepartmentId == departmentId).ToListAsync();
        var teamLeads = teams.Where(t => t.LeadUserId.HasValue && users.Any(u =>
            u.Id == t.LeadUserId.Value && AccessService.Role(u) == "Team Lead")).ToList();
        Leads = teamLeads.Select(t => new LeadOption(t.LeadUserId!.Value, people[t.LeadUserId.Value].Name))
            .DistinctBy(t => t.Id).OrderBy(t => t.Name).ToList();

        var allowed = people.Keys.ToHashSet();
        if (leadId.HasValue)
        {
            var teamIds = teamLeads.Where(t => t.LeadUserId == leadId).Select(t => t.Id).ToList();
            if (teamIds.Count == 0) return StatusCode(403);
            var memberIds = await db.TeamMemberships.AsNoTracking()
                .Where(m => teamIds.Contains(m.TeamId)).Select(m => m.UserId).ToListAsync();
            memberIds.Add(leadId.Value); // Include the Team Lead's own timesheets.
            allowed.IntersectWith(memberIds);
        }
        Employees = allowed.Select(id => people[id]).OrderBy(p => p.Name).ThenBy(p => p.Username).ToList();
        if (employeeId.HasValue && !allowed.Contains(employeeId.Value)) return StatusCode(403);
        if (employeeId.HasValue) allowed.IntersectWith(new[] { employeeId.Value });

        // An owning team's department takes precedence. Unmapped records can be included
        // only when their stored department name matches the Manager's actual department.
        var departmentKey = department.Name.Trim().ToUpperInvariant();
        var recordsQuery = db.MDRecords.AsNoTracking().Where(r =>
            (r.TeamId.HasValue && r.Team!.DepartmentId == departmentId) ||
            (!r.TeamId.HasValue && r.DepartmentName != null && r.DepartmentName.Trim().ToUpper() == departmentKey));
        var records = await recordsQuery.Select(r => new { r.Id, r.RecordID, r.MilestoneName, r.AssignedTo })
            .OrderBy(r => r.RecordID).ThenBy(r => r.Id).ToListAsync();
        var scopedRecordIds = recordsQuery.Select(r => r.Id);
        var selectedIds = allowed.ToArray();

        // Read only completed recorded entries, not running timers or other users' private drafts.
        // Both employee and linked milestone must be within the department for linked reports.
        var rawEntries = await db.TimeEntries.AsNoTracking()
            .Where(e => selectedIds.Contains(e.UserId) && e.EndUtc.HasValue &&
                (e.UserId == actor.Id || e.Status != "Draft") &&
                (e.TargetId == null || scopedRecordIds.Contains(e.Target!.Task.DeliverableId)))
            .Select(e => new
            {
                Entity = e,
                RecordId = e.TargetId.HasValue ? (long?)e.Target!.Task.DeliverableId : null,
                TargetNumber = e.TargetId.HasValue ? e.Target!.TargetNumber : null
            }).OrderByDescending(e => e.Entity.StartUtc).ThenByDescending(e => e.Entity.Id).ToListAsync();

        var entries = rawEntries.Select(r =>
        {
            var e = r.Entity;
            var start = TimesheetsModel.Local(e.StartUtc);
            var timed = e.EndUtc.HasValue && e.EndUtc.Value > e.StartUtc;
            var description = string.IsNullOrWhiteSpace(r.TargetNumber) ? e.Description :
                (string.IsNullOrWhiteSpace(e.Description) ? r.TargetNumber : r.TargetNumber + " · " + e.Description);
            return new
            {
                r.RecordId,
                Detail = new Entry(e.Id, e.UserId, people[e.UserId].Name, Category(e), description,
                    start.Date, timed ? start : null, timed ? TimesheetsModel.Local(e.EndUtc!.Value) : null,
                    e.WorkMinutes, e.Status, e.Remarks ?? "")
            };
        }).ToList();
        var byRecord = entries.Where(e => e.RecordId.HasValue).ToLookup(e => e.RecordId!.Value, e => e.Detail);

        // Collect actual language/target assignments and the primary M&D assignee.
        // Use a single row per M&D record, regardless of how many targets or time entries it has.
        var taskAssignments = await db.DeliverableTasks.AsNoTracking()
            .Where(t => scopedRecordIds.Contains(t.DeliverableId) && selectedIds.Contains(t.AssignedUserId))
            .Select(t => new { RecordId = t.DeliverableId, UserId = t.AssignedUserId }).ToListAsync();
        var targetAssignments = await db.DeliverableTargets.AsNoTracking()
            .Where(t => scopedRecordIds.Contains(t.Task.DeliverableId) && selectedIds.Contains(t.AssignedUserId))
            .Select(t => new { RecordId = t.Task.DeliverableId, UserId = t.AssignedUserId }).ToListAsync();
        var assignments = taskAssignments.Concat(targetAssignments).ToLookup(x => x.RecordId, x => x.UserId);
        // The legacy AssignedTo string may be a username or a unique full name.
        // Resolve it exactly as the existing access service does, never by substring matching.
        var primaryNames = records.Select(r => r.AssignedTo).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct().ToArray();
        var nameMatches = primaryNames.Length == 0 ? new List<Person>() :
            await db.PortalUsers.AsNoTracking()
                .Where(u => primaryNames.Contains(u.Username) || primaryNames.Contains(u.FullName))
                .Select(u => new Person(u.Id, u.Username, u.FullName)).ToListAsync();
        foreach (var record in records)
        {
            var ids = assignments[record.Id].ToHashSet();
            if (!string.IsNullOrWhiteSpace(record.AssignedTo))
            {
                var match = nameMatches.FirstOrDefault(u => u.Username.Equals(record.AssignedTo, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    var fullMatches = nameMatches.Where(u => u.Name.Equals(record.AssignedTo, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                    if (fullMatches.Count == 1) match = fullMatches[0];
                }
                if (match != null && allowed.Contains(match.Id)) ids.Add(match.Id);
            }
            var details = byRecord[record.Id].ToList();
            if ((leadId.HasValue || employeeId.HasValue) && ids.Count == 0 && details.Count == 0) continue;
            Milestones.Add(new MilestoneReport(record.Id, record.RecordID, record.MilestoneName ?? "",
                ids.Select(id => people[id]).OrderBy(p => p.Name).ThenBy(p => p.Username).ToList(), details));
        }

        // Manual timesheets have TargetId=null. They cannot be reliably associated with an M&D record.
        // Keep ALL these entries in Meetings (including work, support and leave categories).
        Meetings = entries.Where(e => !e.RecordId.HasValue).Select(e => e.Detail)
            .GroupBy(e => e.EmployeeId)
            .Select(g => new MeetingReport(g.Key, people[g.Key].Name, g.ToList()))
            .OrderBy(g => g.Employee).ThenBy(g => g.EmployeeId).ToList();
        return null;
    }

    public async Task<IActionResult> OnGetExportAsync(string? scope = null, long? recordId = null,
        long? meetingEmployeeId = null, long? leadId = null, long? employeeId = null,
        string? period = null, DateOnly? referenceDate = null, DateOnly? from = null, DateOnly? to = null)
    {
        var actor = await new AccessService(db).Current(HttpContext);
        if (actor == null) return RedirectToPage("/Login");
        if (AccessService.Role(actor) != "Manager") return NotFound(); // Preserve retired export for all other roles.
        if (scope is not ("All" or "Milestone" or "Meetings")) return NotFound();
        if (!ModelState.IsValid) return BadRequest("Invalid report filters or dates.");
        var denied = await LoadAsync(actor, leadId, employeeId);
        if (denied != null) return denied;
        if (Notice != null) return BadRequest(Notice);

        // Reject forged IDs, even if the identifier exists in another department or outside the current team filter.
        List<ExportRow> rows;
        if (scope == "Milestone")
        {
            var record = Milestones.SingleOrDefault(r => r.Id == recordId);
            if (record == null || meetingEmployeeId.HasValue) return StatusCode(403);
            rows = record.Entries.Select(e => new ExportRow(record.RecordId, record.Milestone, e)).ToList();
        }
        else if (scope == "Meetings")
        {
            var meeting = Meetings.SingleOrDefault(r => r.EmployeeId == meetingEmployeeId);
            if (meeting == null || recordId.HasValue) return StatusCode(403);
            rows = meeting.Entries.Select(e => new ExportRow("", "", e)).ToList();
        }
        else
        {
            if (recordId.HasValue || meetingEmployeeId.HasValue) return BadRequest("Invalid export scope.");
            rows = Milestones.SelectMany(r => r.Entries.Select(e => new ExportRow(r.RecordId, r.Milestone, e)))
                .Concat(Meetings.SelectMany(r => r.Entries.Select(e => new ExportRow("", "", e)))).ToList();
        }

        if (!TryRange(period ?? "All", referenceDate, from, to, out var start, out var end))
            return BadRequest("Select a valid report period and date range.");
        // The report uses each entry's recorded start date in IST (inclusive).
        if (start.HasValue) rows = rows.Where(r => DateOnly.FromDateTime(r.Entry.Date) >= start.Value).ToList();
        if (end.HasValue) rows = rows.Where(r => DateOnly.FromDateTime(r.Entry.Date) <= end.Value).ToList();
        rows = rows.OrderBy(r => r.Entry.Date).ThenBy(r => r.Entry.Employee).ThenBy(r => r.Entry.Id).ToList();
        var scopeLabel = scope == "Milestone" ? "Milestone: " + Milestones.Single(r => r.Id == recordId).RecordId :
            scope == "Meetings" ? "Meetings: " + Meetings.Single(r => r.EmployeeId == meetingEmployeeId).Employee :
            "All selected timesheets";
        return BuildWorkbook(rows, scope, scopeLabel, start, end);
    }

    private static bool TryRange(string period, DateOnly? reference, DateOnly? from, DateOnly? to,
        out DateOnly? start, out DateOnly? end)
    {
        start = end = null;
        if (period == "All") return true;
        if (period == "Custom")
        {
            if (!from.HasValue || !to.HasValue || from.Value > to.Value) return false;
            start = from; end = to;
            return true;
        }
        if (!reference.HasValue) return false;
        var day = reference.Value;
        try
        {
            switch (period)
            {
                case "Daily": start = end = day; break;
                case "Weekly":
                    start = day.AddDays(-((int)day.DayOfWeek + 6) % 7);
                    end = start.Value.AddDays(6); break;
                case "Monthly":
                    start = new DateOnly(day.Year, day.Month, 1);
                    end = new DateOnly(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month)); break;
                default: return false;
            }
        }
        catch (ArgumentOutOfRangeException) { return false; }
        return true;
    }

    private IActionResult BuildWorkbook(List<ExportRow> rows, string scope, string scopeLabel, DateOnly? start, DateOnly? end)
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Timesheets");
        string[] headers = ["Record ID", "Milestone Name", "Employee", "Date (IST)", "Category", "Task Description",
            "Start (IST)", "End (IST)", "Recorded Hours", "Approval Status", "Remarks", "Timesheet ID"];
        Header(sheet, headers);
        var row = 2;
        foreach (var item in rows)
        {
            var e = item.Entry;
            sheet.Cell(row, 1).Value = item.RecordId;
            sheet.Cell(row, 2).Value = item.Milestone;
            sheet.Cell(row, 3).Value = e.Employee;
            sheet.Cell(row, 4).Value = e.Date;
            sheet.Cell(row, 4).Style.DateFormat.Format = "dd mmm yyyy";
            sheet.Cell(row, 5).Value = e.Category;
            sheet.Cell(row, 6).Value = e.Description;
            if (e.Start.HasValue) { sheet.Cell(row, 7).Value = e.Start.Value; sheet.Cell(row, 7).Style.DateFormat.Format = "dd mmm yyyy hh:mm"; }
            if (e.End.HasValue) { sheet.Cell(row, 8).Value = e.End.Value; sheet.Cell(row, 8).Style.DateFormat.Format = "dd mmm yyyy hh:mm"; }
            if (e.Minutes.HasValue) WriteDuration(sheet.Cell(row, 9), e.Minutes.Value);
            sheet.Cell(row, 10).Value = e.Status;
            sheet.Cell(row, 11).Value = e.Remarks;
            sheet.Cell(row, 12).Value = e.Id.ToString();
            row++;
        }
        if (row > 2) sheet.Range(1, 1, row - 1, headers.Length).SetAutoFilter();
        sheet.Cell(row, 8).Value = "Total recorded";
        WriteDuration(sheet.Cell(row, 9), Total(rows.Select(r => r.Entry)));
        sheet.Range(row, 8, row, 9).Style.Font.Bold = true;
        var widths = new double[] { 17, 36, 26, 17, 25, 50, 24, 24, 18, 19, 45, 17 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
        sheet.Column(2).Style.Alignment.WrapText = true;
        sheet.Column(6).Style.Alignment.WrapText = true;
        sheet.Column(11).Style.Alignment.WrapText = true;
        sheet.SheetView.FreezeRows(1);

        var summary = book.Worksheets.Add("Summary");
        Header(summary, ["Report", "Value"]);
        summary.Cell(2, 1).Value = "Department"; summary.Cell(2, 2).Value = DepartmentName;
        summary.Cell(3, 1).Value = "Scope"; summary.Cell(3, 2).Value = scopeLabel;
        summary.Cell(4, 1).Value = "Team Lead"; summary.Cell(4, 2).Value = Leads.FirstOrDefault(l => l.Id == LeadId)?.Name ?? "All Teams";
        summary.Cell(5, 1).Value = "Employee"; summary.Cell(5, 2).Value = Employees.FirstOrDefault(p => p.Id == EmployeeId)?.Name ?? "All Employees";
        summary.Cell(6, 1).Value = "Period (IST)"; summary.Cell(6, 2).Value = start.HasValue ? $"{start:dd MMM yyyy} – {end:dd MMM yyyy}" : "All Records";
        summary.Cell(7, 1).Value = "Recorded entries"; summary.Cell(7, 2).Value = rows.Count;
        summary.Cell(8, 1).Value = "Total recorded hours"; WriteDuration(summary.Cell(8, 2), Total(rows.Select(r => r.Entry)));
        summary.Cell(9, 1).Value = "Total approved hours"; WriteDuration(summary.Cell(9, 2), Total(rows.Where(r => r.Entry.Status == "Approved").Select(r => r.Entry)));
        summary.Cell(11, 1).Value = "Category"; summary.Cell(11, 2).Value = "Entries";
        summary.Cell(11, 3).Value = "Recorded hours"; summary.Cell(11, 4).Value = "Approved hours";
        summary.Range(11, 1, 11, 4).Style.Font.Bold = true;
        row = 12;
        foreach (var group in rows.GroupBy(r => r.Entry.Category).OrderBy(g => g.Key))
        {
            summary.Cell(row, 1).Value = group.Key;
            summary.Cell(row, 2).Value = group.Count();
            WriteDuration(summary.Cell(row, 3), Total(group.Select(r => r.Entry)));
            WriteDuration(summary.Cell(row, 4), Total(group.Where(r => r.Entry.Status == "Approved").Select(r => r.Entry)));
            row++;
        }
        row += 2;
        summary.Cell(row, 1).Value = "Employee"; summary.Cell(row, 2).Value = "Entries";
        summary.Cell(row, 3).Value = "Recorded hours"; summary.Cell(row, 4).Value = "Approved hours";
        summary.Range(row, 1, row, 4).Style.Font.Bold = true;
        row++;
        foreach (var group in rows.GroupBy(r => new { r.Entry.EmployeeId, r.Entry.Employee }).OrderBy(g => g.Key.Employee))
        {
            summary.Cell(row, 1).Value = group.Key.Employee;
            summary.Cell(row, 2).Value = group.Count();
            WriteDuration(summary.Cell(row, 3), Total(group.Select(r => r.Entry)));
            WriteDuration(summary.Cell(row, 4), Total(group.Where(r => r.Entry.Status == "Approved").Select(r => r.Entry)));
            row++;
        }
        summary.Column(1).Width = 36; summary.Column(2).Width = 48;
        summary.Column(3).Width = 22; summary.Column(4).Width = 22;
        summary.SheetView.FreezeRows(1);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        var filename = $"PMT-Timesheets-{scope}-{Today:yyyyMMdd}.xlsx";
        return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", filename);
    }

    private static void Header(IXLWorksheet sheet, string[] headers)
    {
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        var range = sheet.Range(1, 1, 1, headers.Length);
        range.Style.Fill.BackgroundColor = XLColor.FromHtml("#173B5E");
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Font.Bold = true;
    }

    private static void WriteDuration(IXLCell cell, long minutes)
    {
        cell.Value = minutes / 1440.0;
        cell.Style.NumberFormat.Format = "[h]:mm";
    }
}
