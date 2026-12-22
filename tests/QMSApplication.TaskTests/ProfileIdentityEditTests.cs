using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class ProfileIdentityEditTests
{
    [Fact]
    public async Task RenameKeepsDirectAssignmentsAndNotificationsAndRejectsDuplicateContactValues()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        await connection.OpenAsync();
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = new PortalUser { Username = "worker", FullName = "Worker Name", Email = "worker@example.test", Role = "User" };
        var other = new PortalUser { Username = "taken", FullName = "Other Name", MobileNumber = "+91 90000 00000" };
        var assigned = new MDEntity { RecordID = "MD-1", AssignedTo = "worker" };
        var legacy = new MDEntity { RecordID = "MD-2", AssignedTo = "Worker Name" };
        var untouched = new MDEntity { RecordID = "MD-3", AssignedTo = "taken" };
        var acknowledgement = new NotificationUserStatus { NotificationId = 1, Username = "worker", IsAcknowledged = true };
        db.AddRange(user, other, assigned, legacy, untouched, acknowledgement);
        await db.SaveChangesAsync();

        Assert.NotNull(await new ProfileIdentityEdit("New Name", "taken", "9123456789").Apply(db, user, validateOnly: true));
        Assert.NotNull(await new ProfileIdentityEdit("New Name", "new-worker", "9000000000").Apply(db, user, validateOnly: true));
        foreach (var invalid in new[] { null, "", "123456789", "12345678901", "12345a7890", " 9123456789", "91234 56789", "９１２３４５６７８９" })
            Assert.Equal(RegistrationInputRules.MobileError,
                await new ProfileIdentityEdit("New Name", "new-worker", invalid).Apply(db, user, validateOnly: true));
        var edit = new ProfileIdentityEdit("New Name", "new-worker", "9123456789");
        Assert.Null(await edit.Apply(db, user, validateOnly: true));
        Assert.Equal("worker", user.Username);

        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.Null(await edit.Apply(db, user));
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        Assert.Equal("new-worker", user.Username);
        Assert.Equal("New Name", user.FullName);
        Assert.Equal("9123456789", user.MobileNumber);
        Assert.Equal("worker@example.test", user.Email);
        Assert.Equal("new-worker", assigned.AssignedTo);
        Assert.Equal("new-worker", legacy.AssignedTo);
        Assert.Equal("taken", untouched.AssignedTo);
        Assert.Equal("new-worker", acknowledgement.Username);
        Assert.True(acknowledgement.IsAcknowledged);
    }
}
