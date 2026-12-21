using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QMSApplication.Models;
using QMSApplication.Pages;
using QMSApplication.Security;
using Xunit;

namespace QMSApplication.TaskTests;

public class ConfirmProfileChangeTests
{
    [Fact]
    public async Task WrongPasswordKeepsDraftAndCorrectPasswordSavesItOnlyOnce()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("ascii_general_ci", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        await using var db = new QMSPortalDbContext(new DbContextOptionsBuilder<QMSPortalDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        const string password = "Testpass1!";
        var user = new PortalUser { Username = "worker", FullName = "Worker Name", Email = "worker@example.test" };
        user.PasswordHash = new PasswordHasher<PortalUser>().HashPassword(user, password);
        db.Add(user);
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext { Session = new MemorySession() };
        http.Items[typeof(AccessService)] = user;
        PendingProfileChange.Store(http.Session, user, new ProfileIdentityEdit("Updated Name", "updated-worker", "9123456789"));
        var id = PendingProfileChange.Get(http.Session, user)!.Id;
        ConfirmProfileChangeModel PageFor(string input, Guid draftId) => new(db, new AccessService(db), NullLogger<ConfirmProfileChangeModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new TestTempData()),
            DraftId = draftId, CurrentPassword = input
        };

        Assert.Equal("worker", (await db.PortalUsers.AsNoTracking().SingleAsync()).Username);
        Assert.IsType<PageResult>(await PageFor(password, Guid.NewGuid()).OnPostAsync());
        var wrong = PageFor("wrong password", id);
        Assert.IsType<PageResult>(await wrong.OnPostAsync());
        Assert.Contains("incorrect", wrong.Error);
        Assert.Null(wrong.CurrentPassword);
        Assert.Equal("worker", (await db.PortalUsers.AsNoTracking().SingleAsync()).Username);

        Assert.Equal("/MyProfile", Assert.IsType<RedirectToPageResult>(await PageFor(password, id).OnPostAsync()).PageName);
        var saved = await db.PortalUsers.AsNoTracking().SingleAsync();
        Assert.Equal("Updated Name", saved.FullName);
        Assert.Equal("updated-worker", saved.Username);
        Assert.Equal("9123456789", saved.MobileNumber);
        Assert.Equal("worker@example.test", saved.Email);
        Assert.Equal("updated-worker", http.Session.GetString("Username"));
        Assert.Null(PendingProfileChange.Get(http.Session, saved));
        Assert.IsType<PageResult>(await PageFor(password, id).OnPostAsync());
    }

    private sealed class TestTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class MemorySession : ISession
    {
        private readonly Dictionary<string, byte[]> data = new();
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => data.Keys;
        public void Clear() => data.Clear();
        public void Remove(string key) => data.Remove(key);
        public void Set(string key, byte[] value) => data[key] = value;
        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? value) => data.TryGetValue(key, out value);
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
