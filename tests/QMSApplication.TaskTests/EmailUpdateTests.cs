using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QMSApplication.Models;
using QMSApplication.Security;
using Xunit;
namespace QMSApplication.TaskTests;
public class EmailUpdateTests
{
    private sealed class Mail : IRegistrationEmailSender
    {
        public bool IsConfigured => true;
        public string Code = "", Recipient = "";
        public Task SendAsync(string recipient, string code, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendEmailUpdateAsync(string recipient, string code, CancellationToken ct = default) { Recipient = recipient; Code = code; return Task.CompletedTask; }
    }
    [Fact] public async Task EmailChangesOnlyAfterCorrectBrowserBoundOtpAndRejectsReplay()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        connection.CreateCollation("ascii_general_ci", (a,b) => string.Compare(a,b,StringComparison.OrdinalIgnoreCase));
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = new PortalUser { Username = "person", FullName = "Person", Email = "old@example.test" };
        user.PasswordHash = new PasswordHasher<PortalUser>().HashPassword(user, "OldPassword12345!");
        db.PortalUsers.AddRange(user, new PortalUser { Username = "other", FullName = "Other", Email = "taken@example.test" }); await db.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions()); var mail = new Mail();
        var svc = new EmailUpdateService(db, mail, ContactRulesTests.TestRules(), cache, TimeProvider.System);
        var owner = RegistrationOtpService.NewOwner(); var stamp = user.SecurityStamp;
        Assert.NotNull(await svc.Start(user, owner, "new@gmail.com", "OldPassword12345!"));
        Assert.NotNull(await svc.Start(user, owner, "taken@example.test", "OldPassword12345!"));
        Assert.NotNull(await svc.Start(user, owner, "new@example.test", "incorrect"));
        Assert.Null(await svc.Start(user, owner, "new@example.test", "OldPassword12345!"));
        Assert.Equal("new@example.test", mail.Recipient); Assert.Equal("old@example.test", user.Email);
        Assert.NotNull((await svc.Verify(user, RegistrationOtpService.NewOwner(), mail.Code)).Error);
        Assert.NotNull((await svc.Verify(user, owner, mail.Code == "000000" ? "111111" : "000000")).Error);
        Assert.Equal("old@example.test", user.Email);
        Assert.Null((await svc.Verify(user, owner, mail.Code)).Error);
        Assert.Equal("new@example.test", user.Email); Assert.NotEqual(stamp, user.SecurityStamp);
        Assert.NotNull((await svc.Verify(user, owner, mail.Code)).Error);
    }
}
