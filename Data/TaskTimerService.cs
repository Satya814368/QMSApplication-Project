using System.Data;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;

namespace QMSApplication.Data;

public sealed class TaskTimerService(QMSPortalDbContext db)
{
    internal static readonly TimeZoneInfo OfficeTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    public async Task<string?> StartAsync(PortalUser actor, long targetId, DateTime utcNow)
    {
        if (!actor.IsActive || !actor.IsApproved || AccessService.Role(actor) == "Guest")
            return "You cannot start a task timer.";

        var localTime = TimeZoneInfo.ConvertTimeFromUtc(utcNow, OfficeTimeZone).TimeOfDay;
        if (localTime < TimeSpan.FromHours(9) || localTime >= TimeSpan.FromHours(18) ||
            (localTime >= TimeSpan.FromHours(13) && localTime < TimeSpan.FromHours(14)))
            return "Start time must be within office working hours, excluding lunch.";

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            if (await db.TimeEntries.AnyAsync(x => x.UserId == actor.Id && x.EndUtc == null))
                return "End your current timer first.";

            var target = await db.DeliverableTargets.Include(t => t.Steps)
                .Include(t => t.Task).ThenInclude(t => t.Deliverable)
                .SingleOrDefaultAsync(t => t.Id == targetId && t.AssignedUserId == actor.Id && !t.IsCancelled);
            if (target == null) return "Select a non-cancelled task assigned to you.";
            if (target.Steps.Count == 0) return "This task has no workflow steps. Ask your team lead to check it before starting the timer.";

            // Use the existing workflow as the shared source of task status.
            var before = TaskWorkflow.TargetStatus(target);
            var step = target.Steps.Any(s => s.Status == "In Progress") ? null :
                target.Steps.OrderBy(s => s.StepNumber).FirstOrDefault(s => s.Status == "Not Started");
            if (step != null && before != "Completed")
            {
                step.Status = "In Progress";
                target.UpdatedBy = actor.Username;
                target.UpdatedAtUtc = utcNow;
                target.ConcurrencyToken = Guid.NewGuid();
                db.MDAuditLogs.Add(new MDAuditLog
                {
                    TimestampUtc = utcNow, Username = actor.Username, RecordCode = target.Task.Deliverable.RecordID,
                    Action = "Timer started", ChangedField = $"Target #{target.Id} / step {step.StepNumber} status",
                    OldValue = "Not Started", NewValue = "In Progress"
                });
            }

            var entry = new TimeEntry { UserId = actor.Id, TargetId = target.Id, Kind = "Task",
                StartUtc = utcNow, CreatedUtc = utcNow, CreatedById = actor.Id };
            db.TimeEntries.Add(entry);
            await db.SaveChangesAsync();
            db.TimeEntryAudits.Add(new TimeEntryAudit
            {
                EntryId = entry.Id, ActorId = actor.Id, Action = "Start", AtUtc = utcNow,
                Details = $"Target #{target.Id}: {before} → {TaskWorkflow.TargetStatus(target)}."
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return null;
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            return "The timer could not start. Refresh to check the latest task and timer status, then try again.";
        }
    }
}
