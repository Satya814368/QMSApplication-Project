using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QMSApplication.Models;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class ProfileEmailVerificationTests
{
    [Fact]
    public async Task EmailOtpGoesToNewAddressAndOnlyVerifiedEmailIsChanged()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var user = new PortalUser { Username = "worker", FullName = "Worker Name", Email = "old@example.test",
            MobileNumber = "9123456789", IsActive = true, IsApproved = true };
        db.PortalUsers.Add(user);
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sender = new EmailSender();
        var updates = new EmailUpdateService(db, sender, ContactRulesTests.TestRules(), cache, TimeProvider.System);
        var owner = RegistrationOtpService.NewOwner();
        Assert.Null(await updates.Start(user, owner, "new@example.test"));
        Assert.Equal("new@example.test", sender.Recipient);
        Assert.Equal("old@example.test", (await db.PortalUsers.AsNoTracking().SingleAsync()).Email);

        var wrong = sender.Code == "000000" ? "111111" : "000000";
        Assert.NotNull((await updates.Verify(user, owner, wrong)).Error);
        Assert.Equal("old@example.test", (await db.PortalUsers.AsNoTracking().SingleAsync()).Email);
        Assert.Null((await updates.Verify(user, owner, sender.Code)).Error);

        var saved = await db.PortalUsers.AsNoTracking().SingleAsync();
        Assert.Equal("new@example.test", saved.Email);
        Assert.Equal("worker", saved.Username);
        Assert.Equal("Worker Name", saved.FullName);
        Assert.Equal("9123456789", saved.MobileNumber);
    }

    private sealed class EmailSender : IRegistrationEmailSender
    {
        public bool IsConfigured => true;
        public string Recipient { get; private set; } = "";
        public string Code { get; private set; } = "";
        public Task SendAsync(string recipient, string code, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task SendEmailUpdateAsync(string recipient, string code, CancellationToken cancellationToken = default)
        {
            Recipient = recipient;
            Code = code;
            return Task.CompletedTask;
        }
    }
}
