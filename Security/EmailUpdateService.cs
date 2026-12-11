using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QMSApplication.Models;
namespace QMSApplication.Security;

// A short-lived, server-only challenge. Restarting the application invalidates pending updates.
public sealed class EmailUpdateService(QMSPortalDbContext db, IRegistrationEmailSender sender, AccountContactRules rules, IMemoryCache cache, TimeProvider clock)
{
    private sealed record Pending(string Owner, Guid Stamp, string Email, string Hash, DateTime Expires, int Attempts);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    public bool Ready => sender.CanSendPasswordReset && rules.Domains.Length > 0;
    public string[] Domains => rules.Domains;
    private static string Key(long id) => "EmailUpdate:" + id;
    private static string LimitKey(long id) => "EmailUpdateLimit:" + id;
    private static string Hash(string owner, string code) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(owner), Encoding.UTF8.GetBytes(code)));
    private Pending? Find(PortalUser actor, string owner) => cache.TryGetValue<Pending>(Key(actor.Id), out var p) && p != null && p.Owner == owner && p.Stamp == actor.SecurityStamp && p.Expires > Now && p.Attempts < 5 ? p : null;
    public string? PendingEmail(PortalUser actor, string owner) => Find(actor, owner)?.Email;
    public async Task<string?> Start(PortalUser actor, string owner, string? email, string? password)
    {
        if (!Ready) return "Email verification is not configured. Contact Admin.";
        email = email?.Trim().ToLowerInvariant() ?? "";
        if (rules.EmailError(email) is { } error) return error;
        if (string.Equals(actor.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase)) return "Enter a different email address.";
        if (password == null || password.Length > 128 || string.IsNullOrEmpty(actor.PasswordHash) ||
            new PasswordHasher<PortalUser>().VerifyHashedPassword(actor, actor.PasswordHash, password) == PasswordVerificationResult.Failed) return "Current password is incorrect.";
        await Gate.WaitAsync();
        try
        {
            var history = cache.Get<List<DateTime>>(LimitKey(actor.Id))?.Where(t => t > Now.AddHours(-1)).ToList() ?? [];
            if (history.Count >= 3 || history.Any(t => t > Now.AddSeconds(-60))) return "Wait 60 seconds between requests. Maximum 3 codes per hour.";
            if (await AccountContactRules.EmailExists(db, email, actor.Id)) return "Email address is already registered.";
            history.Add(Now); cache.Set(LimitKey(actor.Id), history, TimeSpan.FromHours(1));
            cache.Remove(Key(actor.Id));
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            try { await sender.SendEmailUpdateAsync(email, code); }
            catch (RegistrationEmailDeliveryException) { return "The OTP could not be sent. Check the address or contact Admin."; }
            cache.Set(Key(actor.Id), new Pending(owner, actor.SecurityStamp, email, Hash(owner, code), Now.AddMinutes(5), 0), TimeSpan.FromMinutes(5));
            return null;
        }
        finally { Gate.Release(); }
    }
    public async Task<(Guid? Stamp, string? Error)> Verify(PortalUser actor, string owner, string? code)
    {
        await Gate.WaitAsync();
        try
        {
            var p = Find(actor, owner);
            if (p == null) return (null, "Verification denied. Request a new OTP.");
            if (code == null || code.Length != 6 || !code.All(c => c is >= '0' and <= '9') || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.Hash), Encoding.UTF8.GetBytes(Hash(owner, code))))
            {
                var attempts = p.Attempts + 1;
                if (attempts >= 5) cache.Remove(Key(actor.Id)); else cache.Set(Key(actor.Id), p with { Attempts = attempts }, p.Expires - Now > TimeSpan.Zero ? p.Expires - Now : TimeSpan.FromMilliseconds(1));
                return (null, $"Verification denied. {5 - attempts} attempt(s) remaining.");
            }
            cache.Remove(Key(actor.Id));
            if (rules.EmailError(p.Email) is { } error) return (null, error);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var user = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == actor.Id && u.IsActive && u.IsApproved && u.SecurityStamp == p.Stamp);
            if (user == null) return (null, "Your account changed. Sign in and try again.");
            if (await AccountContactRules.EmailExists(db, p.Email, user.Id)) return (null, "Email address is already registered.");
            var oldEmail = user.Email;
            user.Email = p.Email; user.SecurityStamp = Guid.NewGuid(); user.Version = Guid.NewGuid();
            foreach (var c in await db.PasswordRecoveryChallenges.Where(c => c.UserId == user.Id && !c.IsConsumed).ToListAsync())
            { c.IsConsumed = true; c.CodeHash = ""; c.Version = Guid.NewGuid(); }
            foreach (var grant in await db.PasswordResetRequests.Where(x => x.UserId == user.Id && !x.IsClosed).ToListAsync())
            { grant.IsClosed = true; grant.Version = Guid.NewGuid(); }
            db.TeamAuditEvents.Add(new TeamAuditEvent { TimestampUtc = Now, Username = user.Username, Action = "Email updated after OTP verification", DetailsJson = JsonSerializer.Serialize(new { UserId = user.Id, PreviousEmail = oldEmail, NewEmail = user.Email }) });
            await db.SaveChangesAsync(); await tx.CommitAsync(); return (user.SecurityStamp, null);
        }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); return (null, "The account changed or the email is already in use. Start again."); }
        finally { Gate.Release(); }
    }
    public async Task Cancel(PortalUser actor, string owner)
    {
        await Gate.WaitAsync(); try { if (Find(actor, owner) != null) cache.Remove(Key(actor.Id)); } finally { Gate.Release(); }
    }
}
