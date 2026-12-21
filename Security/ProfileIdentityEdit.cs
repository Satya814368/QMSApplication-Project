using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;

namespace QMSApplication.Security;

public sealed record ProfileIdentityEdit(string FullName, string Username, string? MobileNumber)
{
    public const string UsernamePattern = "[A-Za-z0-9_.-]{3,100}";

    // Apply changes only inside the caller's transaction, before saving the account.
    public async Task<string?> Apply(QMSPortalDbContext db, PortalUser user, bool validateOnly = false)
    {
        var fullName = FullName.Trim();
        var username = Username.Trim();
        var mobile = MobileNumber?.Trim();
        if (fullName.Length is < 2 or > 200) return "Enter a full name of 2–200 characters.";
        if (username != user.Username && (username.Length == 0 || !new RegularExpressionAttribute(UsernamePattern).IsValid(username)))
            return "Use 3–100 letters, digits, dots, underscores or hyphens for the username, or keep your existing username.";
        return await ApplyValidated(db, user, fullName, username, mobile, validateOnly);
    }

    private async Task<string?> ApplyValidated(QMSPortalDbContext db, PortalUser user, string fullName, string username, string? mobile, bool validateOnly)
    {
        var oldUsername = user.Username;
        var oldName = user.FullName;
        var oldMobile = user.MobileNumber;
        if (string.IsNullOrEmpty(mobile)) mobile = null;
        var otherUsers = db.PortalUsers.Where(u => u.Id != user.Id);
        if (mobile != oldMobile && mobile != null)
        {
            if (mobile.Length != 10 || mobile.Any(c => c is < '0' or > '9'))
                return "Enter a valid phone number (exactly 10 digits).";
            var phones = await otherUsers.Where(u => u.MobileNumber != null).Select(u => u.MobileNumber).ToListAsync();
            if (phones.Any(p => AccountContactRules.NormalizePhone(p) == AccountContactRules.NormalizePhone(mobile)))
                return "Phone number is already registered.";
        }

        var usernameKey = username.ToLowerInvariant();
        var oldUsernameKey = oldUsername.ToLowerInvariant();
        var nameKey = fullName.ToLowerInvariant();
        var oldNameKey = oldName.ToLowerInvariant();
        if (usernameKey != oldUsernameKey &&
            await otherUsers.AnyAsync(u => u.Username.ToLower() == usernameKey || u.FullName.ToLower() == usernameKey))
            return "That username is already in use.";

        var canCarryName = (username != oldUsername || fullName != oldName) && oldNameKey != "" &&
            !await otherUsers.AnyAsync(u => u.FullName.ToLower() == oldNameKey || u.Username.ToLower() == oldNameKey);
        var records = db.MDRecords.Where(r => r.AssignedTo != null);
        if (nameKey != oldNameKey && oldNameKey != "" && oldNameKey != oldUsernameKey && !canCarryName &&
            !await otherUsers.AnyAsync(u => u.Username.ToLower() == oldNameKey) &&
            await records.AnyAsync(r => r.AssignedTo!.ToLower() == oldNameKey))
            return "Your current name is shared on historical assignments. Ask an Admin to reconcile those records before changing it.";
        if (usernameKey != oldUsernameKey && (!canCarryName || usernameKey != oldNameKey) &&
            await records.AnyAsync(r => r.AssignedTo!.ToLower() == usernameKey))
            return "That username is linked to previous records. Choose a different username.";
        if (usernameKey != oldUsernameKey &&
            (await db.NotificationUserStatuses.AnyAsync(n => n.Username.ToLower() == usernameKey) ||
             await db.TeamAuditEvents.AnyAsync(a => a.Username.ToLower() == usernameKey) ||
             await db.MDAuditLogs.AnyAsync(a => a.Username.ToLower() == usernameKey)))
            return "That username is linked to previous records. Choose a different username.";
        if (nameKey != oldNameKey && nameKey != usernameKey && nameKey != oldUsernameKey &&
            await records.AnyAsync(r => r.AssignedTo!.ToLower() == nameKey) &&
            !await otherUsers.AnyAsync(u => u.Username.ToLower() == nameKey))
            return "That name matches a historical assignment. Contact an Admin to reconcile it first.";

        if (validateOnly) return null;

        if (username != oldUsername || fullName != oldName)
        {
            var ownRecords = await records.Where(r => r.AssignedTo!.ToLower() == oldUsernameKey ||
                (canCarryName && r.AssignedTo!.ToLower() == oldNameKey)).ToListAsync();
            foreach (var record in ownRecords)
            {
                record.AssignedTo = username;
                record.ConcurrencyToken = Guid.NewGuid();
            }
        }
        if (username != oldUsername)
        {
            var notices = await db.NotificationUserStatuses.Where(n => n.Username.ToLower() == oldUsernameKey).ToListAsync();
            foreach (var notice in notices) notice.Username = username;
        }
        user.Username = username;
        user.FullName = fullName;
        user.MobileNumber = mobile;
        if (username != oldUsername || fullName != oldName || mobile != oldMobile)
        {
            db.TeamAuditEvents.Add(new TeamAuditEvent
            {
                Username = username, Action = "Profile details changed", TimestampUtc = DateTime.UtcNow,
                DetailsJson = JsonSerializer.Serialize(new { UserId = user.Id, Before = new { oldUsername, oldName },
                    After = new { username, fullName }, MobileChanged = mobile != oldMobile })
            });
        }
        return null;
    }
}
