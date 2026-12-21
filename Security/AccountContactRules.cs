using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
namespace QMSApplication.Security;

public sealed class AccountContactRules(IConfiguration configuration, QMSPortalDbContext? db = null)
{
    internal static string? NormalizeDomain(string? input)
    {
        var domain = (input ?? "").Trim();
        if (domain.StartsWith('@')) domain = domain[1..];
        domain = domain.ToLowerInvariant();
        return domain.Length <= 253 &&
            Regex.IsMatch(domain, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z")
            ? domain : null;
    }

    private string[] ConfiguredDomains => (configuration.GetSection("Registration:AllowedEmailDomains").Get<string[]>() ?? [])
        .Select(NormalizeDomain).OfType<string>().Distinct(StringComparer.Ordinal).OrderBy(d => d, StringComparer.Ordinal).ToArray();

    public async Task<string[]> GetDomainsAsync()
    {
        if (db == null) return ConfiguredDomains;
        var settings = await db.WorkspaceSettings.AsNoTracking()
            .Where(s => s.Key == RegistrationDomainSettings.ManagedKey || s.Key.StartsWith(RegistrationDomainSettings.Prefix))
            .Select(s => new { s.Key, s.Value }).ToListAsync();
        if (!settings.Any(s => s.Key == RegistrationDomainSettings.ManagedKey)) return ConfiguredDomains;
        return settings.Where(s => s.Key.StartsWith(RegistrationDomainSettings.Prefix, StringComparison.Ordinal))
            .Select(s => NormalizeDomain(s.Value)).OfType<string>().Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal).ToArray();
    }

    public string? EmailError(string? email) => ValidateEmail(email, ConfiguredDomains);
    public async Task<string?> EmailErrorAsync(string? email) => ValidateEmail(email, await GetDomainsAsync());

    private static string? ValidateEmail(string? email, string[] domains)
    {
        email = email?.Trim().ToLowerInvariant() ?? "";
        if (email.Length > 200 || !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email ||
            !Regex.IsMatch(email, @"\A[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)+\z"))
            return "Enter a valid email address (name@company.com).";
        if (domains.Length == 0) return "Company email domains are not configured. Contact Admin.";
        return domains.Contains(parsed.Host, StringComparer.OrdinalIgnoreCase) ? null : "Use an approved company email address: " + string.Join(", ", domains.Select(x => "@" + x)) + ".";
    }
    public static string? NormalizePhone(string? input)
    {
        var phone = input?.Trim() ?? "";
        if (!Regex.IsMatch(phone, @"\A\+?[0-9 ()-]+\z")) return null;
        var digits = new string(phone.Where(c => c is >= '0' and <= '9').ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        // Indian local mobile numbers and their +91 variants represent the same number.
        if (digits.Length == 10 && !phone.StartsWith('+') && !phone.StartsWith("00")) digits = "91" + digits;
        return digits.Length is >= 7 and <= 15 ? (digits.Length == 10 ? "+" + digits : digits) : null;
    }
    public static async Task<string?> DuplicateError(QMSPortalDbContext db, string username, string email, string phone)
    {
        if (await db.PortalUsers.AnyAsync(u => u.Username.Trim().ToLower() == username.ToLower())) return "Username is already registered.";
        if (await EmailExists(db, email)) return "Email address is already registered.";
        var phones = await db.PortalUsers.Where(u => u.MobileNumber != null && u.MobileNumber != "").Select(u => u.MobileNumber).ToListAsync();
        if (phones.Any(x => NormalizePhone(x) == NormalizePhone(phone))) return "Phone number is already registered.";
        return null;
    }
    public static Task<bool> EmailExists(QMSPortalDbContext db, string email, long? exceptId = null)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var users = db.PortalUsers.AsQueryable();
        if (exceptId is long id) users = users.Where(u => u.Id != id);
        return users.AnyAsync(u => u.Email != null && u.Email.Trim().ToLower() == normalized);
    }
}
