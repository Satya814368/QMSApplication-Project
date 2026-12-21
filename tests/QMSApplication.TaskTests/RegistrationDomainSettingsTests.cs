using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using QMSApplication.Models;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class RegistrationDomainSettingsTests
{
    [Fact]
    public async Task AdminCanManageDomainsAndDeletingLastNeverRestoresConfiguredDefaults()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new PortalUser { Username = "admin", FullName = "Admin", Role = "Admin", IsActive = true, IsApproved = true };
        var manager = new PortalUser { Username = "manager", FullName = "Manager", Role = "Manager", IsActive = true, IsApproved = true };
        db.AddRange(admin, manager);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Registration:AllowedEmailDomains:0"] = "existing.test"
        }).Build();
        var rules = new AccountContactRules(config, db);
        var service = new RegistrationDomainSettings(db, rules);

        Assert.Equal("existing.test", Assert.Single(await rules.GetDomainsAsync()));
        Assert.NotNull(await service.Change(manager.Id, null, "new.test", false));
        Assert.NotNull(await service.Change(admin.Id, null, "*.test", false));
        Assert.NotNull(await service.Change(admin.Id, null, "@EXISTING.TEST", false));
        Assert.Empty(await db.WorkspaceSettings.ToListAsync());

        Assert.Null(await service.Change(admin.Id, null, " @NEW.TEST ", false));
        Assert.Equal(new[] { "existing.test", "new.test" }, await rules.GetDomainsAsync());
        Assert.Null(await service.Change(admin.Id, "new.test", "edited.test", false));
        Assert.NotNull(await rules.EmailErrorAsync("person@new.test"));
        Assert.Null(await rules.EmailErrorAsync("person@edited.test"));
        Assert.NotNull(await rules.EmailErrorAsync("person@sub.edited.test"));
        Assert.NotNull(await service.Change(manager.Id, "edited.test", null, true));
        Assert.Null(await service.Change(admin.Id, "edited.test", null, true));
        Assert.Null(await service.Change(admin.Id, "existing.test", null, true));
        Assert.Empty(await rules.GetDomainsAsync());
        Assert.NotNull(await rules.EmailErrorAsync("person@existing.test"));
        Assert.Equal(4, await db.SettingsAuditEvents.CountAsync());
    }
}
