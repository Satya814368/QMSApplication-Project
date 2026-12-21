using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;

namespace QMSApplication.Security;

public sealed class RegistrationDomainSettings(QMSPortalDbContext db, AccountContactRules rules)
{
    internal const string Prefix = "RegEmailDomain:";
    internal const string ManagedKey = "RegistrationEmailDomains.Managed";

    public async Task<string?> Change(long adminId, string? original, string? replacement, bool delete)
    {
        var oldDomain = AccountContactRules.NormalizeDomain(original);
        var newDomain = AccountContactRules.NormalizeDomain(replacement);
        if ((!string.IsNullOrWhiteSpace(original) && oldDomain == null) || (delete && oldDomain == null) ||
            (!delete && newDomain == null))
            return "Enter a valid domain, such as company.com, without an email address or URL.";

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var admin = await db.PortalUsers.AsNoTracking()
                .SingleOrDefaultAsync(u => u.Id == adminId && u.IsActive && u.IsApproved);
            if (admin == null || AccessService.Role(admin) != "Admin")
                return "Only an active Admin can manage approved email domains.";

            var marker = await db.WorkspaceSettings.FindAsync(ManagedKey);
            var domains = await rules.GetDomainsAsync();
            if (oldDomain != null && !domains.Contains(oldDomain, StringComparer.Ordinal))
                return "That domain is no longer on the list. Refresh and try again.";
            if (!delete && newDomain != oldDomain && domains.Contains(newDomain!, StringComparer.Ordinal))
                return "That domain is already approved.";
            if (!delete && newDomain == oldDomain) return null;

            var now = DateTime.UtcNow;
            WorkspaceSetting Entry(string key, string value) =>
                new() { Key = key, Value = value, UpdatedById = adminId, UpdatedUtc = now };
            WorkspaceSetting DomainEntry(string domain) => Entry(DomainKey(domain), domain);

            if (marker == null)
            {
                // The first edit imports the configured list. An empty managed list stays empty.
                db.WorkspaceSettings.Add(Entry(ManagedKey, "true"));
                foreach (var domain in domains.Where(d => d != oldDomain))
                    db.WorkspaceSettings.Add(DomainEntry(domain));
            }
            else if (oldDomain != null)
            {
                var row = await db.WorkspaceSettings.FindAsync(DomainKey(oldDomain));
                if (row == null) return "That domain is no longer on the list. Refresh and try again.";
                db.WorkspaceSettings.Remove(row);
            }
            if (!delete) db.WorkspaceSettings.Add(DomainEntry(newDomain!));
            db.SettingsAuditEvents.Add(new SettingsAuditEvent { ActorId = adminId,
                SettingKey = "RegistrationEmailDomains", PreviousValue = oldDomain,
                NewValue = delete ? null : newDomain, AtUtc = now });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            db.ChangeTracker.Clear();
            return "The email domain list could not be saved. Refresh and try again.";
        }
    }

    private static string DomainKey(string domain) =>
        Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(domain)));
}
