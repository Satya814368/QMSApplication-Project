using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
namespace QMSApplication.Pages;
public class UpdateEmailModel(QMSPortalDbContext db, AccessService access, EmailUpdateService updates, ILogger<UpdateEmailModel> logger) : PageModel
{
    private const string OwnerKey = "EmailUpdateOwner";
    [BindProperty] public Guid ProfileVersion { get; set; }
    [BindProperty] public string? FullName { get; set; }
    [BindProperty] public string? Username { get; set; }
    [BindProperty] public string? MobileNumber { get; set; }
    [BindProperty] public string? NewEmail { get; set; }
    [BindProperty] public string? Code { get; set; }
    public string? RegisteredEmail { get; private set; }
    public string? PendingEmail { get; private set; }
    public bool Ready => updates.EmailDeliveryReady && Domains.Length > 0;
    public string[] Domains { get; private set; } = [];
    public string? ProfileError { get; private set; }
    public string? EmailError { get; private set; }
    private string Owner => HttpContext.Session.GetString(OwnerKey) ?? "";
    private async Task<PortalUser?> Load()
    {
        Response.Headers["Cache-Control"] = "no-store"; Response.Headers["Referrer-Policy"] = "no-referrer";
        var actor = await access.Current(HttpContext);
        if (actor != null)
        {
            Domains = await updates.GetDomainsAsync();
            RegisteredEmail = actor.Email;
            PendingEmail = updates.PendingEmail(actor, Owner);
        }
        return actor;
    }
    public async Task<IActionResult> OnGetAsync()
    {
        var actor = await Load();
        if (actor == null) return RedirectToPage("/Login");
        FillForm(actor);
        return Page();
    }
    public async Task<IActionResult> OnPostSaveProfileAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        NewEmail = null;
        ModelState.Remove(nameof(NewEmail));
        var edit = new ProfileIdentityEdit(FullName ?? "", Username ?? "", MobileNumber);
        try
        {
            if (!ModelState.IsValid) { ProfileError = "Review your profile details."; return Page(); }
            if (ProfileVersion != actor.Version)
            {
                ModelState.Clear();
                FillForm(actor);
                ProfileError = "Your profile changed. Review the current details and try again.";
                return Page();
            }
            ProfileError = await edit.Apply(db, actor, validateOnly: true);
            if (ProfileError != null) return Page();

            PendingProfileChange.Store(HttpContext.Session, actor, edit);
            return RedirectToPage("/ConfirmProfileChange");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { ProfileError = Failure(ex); return Page(); }
    }

    public async Task<IActionResult> OnPostSendAsync()
    {
        var actor = await Load();
        if (actor == null) return RedirectToPage("/Login");
        FillProfileForm(actor);
        Code = null;
        foreach (var field in new[] { nameof(ProfileVersion), nameof(FullName), nameof(Username),
                     nameof(MobileNumber), nameof(Code) })
            ModelState.Remove(field);
        if (PendingEmail != null) return RedirectToPage();
        try
        {
            if (!ModelState.IsValid) { EmailError = "Enter a valid email address."; return Page(); }
            var owner = RegistrationOtpService.NewOwner();
            EmailError = await updates.Start(actor, owner, NewEmail);
            if (EmailError != null) return Page();
            HttpContext.Session.SetString(OwnerKey, owner);
            return RedirectToPage();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            EmailError = Failure(ex);
            return Page();
        }
    }

    private void RefreshSession(string username, string fullName, Guid stamp)
    {
        HttpContext.Session.SetString("Username", username);
        HttpContext.Session.SetString("LoggedInUser", fullName);
        HttpContext.Session.SetString("SecurityStamp", stamp.ToString());
        HttpContext.Session.Remove(OwnerKey);
        PendingProfileChange.Clear(HttpContext.Session);
    }
    private void FillForm(PortalUser actor)
    {
        FillProfileForm(actor);
        NewEmail = actor.Email;
    }

    private void FillProfileForm(PortalUser actor)
    {
        ProfileVersion = actor.Version;
        FullName = actor.FullName;
        Username = actor.Username;
        MobileNumber = actor.MobileNumber;
    }

    public async Task<IActionResult> OnPostVerifyAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        try
        {
            var result = await updates.Verify(actor, Owner, Code);
            if (result.Error != null)
            {
                EmailError = result.Error;
                PendingEmail = updates.PendingEmail(actor, Owner);
                FillForm(actor);
                return Page();
            }
            var saved = await db.PortalUsers.AsNoTracking().SingleAsync(u => u.Id == actor.Id);
            RefreshSession(saved.Username, saved.FullName, result.Stamp!.Value);
            TempData["EmailUpdateSuccess"] = "Email verified and updated.";
            return RedirectToPage("/MyProfile");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { EmailError = Failure(ex); PendingEmail = updates.PendingEmail(actor, Owner); FillForm(actor); return Page(); }
        finally { Code = null; ModelState.Remove(nameof(Code)); }
    }
    public async Task<IActionResult> OnPostCancelAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        await updates.Cancel(actor, Owner); HttpContext.Session.Remove(OwnerKey); return RedirectToPage();
    }
    private string Failure(Exception ex)
    {
        logger.LogWarning("Profile operation failed ({Type}).", ex.GetType().Name);
        return "The change could not be saved right now. Try again.";
    }
}
