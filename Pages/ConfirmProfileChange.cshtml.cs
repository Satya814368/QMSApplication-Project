using System.Data;
using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;

namespace QMSApplication.Pages;

public class ConfirmProfileChangeModel(QMSPortalDbContext db, AccessService access,
    ILogger<ConfirmProfileChangeModel> logger) : PageModel
{
    [BindProperty] public Guid DraftId { get; set; }
    [BindProperty] public string? CurrentPassword { get; set; }
    public string? Error { get; private set; }
    public bool HasDraft { get; private set; }

    private async Task<(PortalUser? Actor, PendingProfileChange? Draft)> Load()
    {
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var actor = await access.Current(HttpContext);
        if (actor == null) return (null, null);
        var draft = PendingProfileChange.Get(HttpContext.Session, actor);
        HasDraft = draft != null;
        return (actor, draft);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var (actor, draft) = await Load();
        if (actor == null) return RedirectToPage("/Login");
        if (draft != null) DraftId = draft.Id;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        try
        {
            var (actor, draft) = await Load();
            if (actor == null) return RedirectToPage("/Login");
            if (draft == null || draft.Id != DraftId || !ModelState.IsValid)
            {
                HasDraft = false;
                return Page();
            }

            // Reload the account and check its saved password hash. The draft never holds a password.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var user = await db.PortalUsers.SingleOrDefaultAsync(u => u.Id == draft.UserId &&
                u.IsActive && u.IsApproved && u.Version == draft.Version && u.SecurityStamp == draft.Stamp);
            if (user == null)
            {
                PendingProfileChange.Clear(HttpContext.Session);
                HasDraft = false;
                return Page();
            }
            if (string.IsNullOrEmpty(CurrentPassword) || CurrentPassword.Length > 128 ||
                string.IsNullOrEmpty(user.PasswordHash) ||
                new PasswordHasher<PortalUser>().VerifyHashedPassword(user, user.PasswordHash, CurrentPassword) ==
                    PasswordVerificationResult.Failed)
            {
                Error = "Current password is incorrect. Your changes were not saved.";
                return Page();
            }

            Error = await draft.Details.Apply(db, user);
            if (Error != null) return Page();
            user.SecurityStamp = Guid.NewGuid();
            user.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            await tx.CommitAsync();

            HttpContext.Session.SetString("Username", user.Username);
            HttpContext.Session.SetString("LoggedInUser", user.FullName);
            HttpContext.Session.SetString("SecurityStamp", user.SecurityStamp.ToString());
            HttpContext.Session.Remove("EmailUpdateOwner");
            PendingProfileChange.Clear(HttpContext.Session);
            TempData["EmailUpdateSuccess"] = "Personal details saved.";
            return RedirectToPage("/MyProfile");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogWarning("Profile confirmation could not be saved ({Type}).", ex.GetType().Name);
            Error = "Your changes could not be saved. Try again.";
            return Page();
        }
        finally
        {
            CurrentPassword = null;
            ModelState.Remove(nameof(CurrentPassword));
        }
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        if (await access.Current(HttpContext) == null) return RedirectToPage("/Login");
        PendingProfileChange.Clear(HttpContext.Session);
        return RedirectToPage("/UpdateEmail");
    }
}
