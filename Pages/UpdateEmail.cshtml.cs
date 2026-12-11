using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Models;
using QMSApplication.Security;
namespace QMSApplication.Pages;
public class UpdateEmailModel(AccessService access, EmailUpdateService updates, ILogger<UpdateEmailModel> logger) : PageModel
{
    private const string OwnerKey = "EmailUpdateOwner";
    [BindProperty] public string? NewEmail { get; set; }
    [BindProperty] public string? CurrentPassword { get; set; }
    [BindProperty] public string? Code { get; set; }
    public string? RegisteredEmail { get; private set; }
    public string? PendingEmail { get; private set; }
    public bool Ready => updates.Ready;
    public string[] Domains => updates.Domains;
    public string? Error { get; private set; }
    private string Owner => HttpContext.Session.GetString(OwnerKey) ?? "";
    private async Task<PortalUser?> Load()
    {
        Response.Headers["Cache-Control"] = "no-store"; Response.Headers["Referrer-Policy"] = "no-referrer";
        var actor = await access.Current(HttpContext);
        if (actor != null) { RegisteredEmail = actor.Email; PendingEmail = updates.PendingEmail(actor, Owner); }
        return actor;
    }
    public async Task<IActionResult> OnGetAsync() => await Load() == null ? RedirectToPage("/Login") : Page();
    public async Task<IActionResult> OnPostSendAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        try
        {
            var owner = RegistrationOtpService.NewOwner();
            Error = await updates.Start(actor, owner, NewEmail, CurrentPassword);
            if (Error != null) return Page();
            HttpContext.Session.SetString(OwnerKey, owner); return RedirectToPage();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { Failure(ex); return Page(); }
        finally { CurrentPassword = Code = null; ModelState.Remove(nameof(CurrentPassword)); ModelState.Remove(nameof(Code)); }
    }
    public async Task<IActionResult> OnPostVerifyAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        try
        {
            var result = await updates.Verify(actor, Owner, Code);
            if (result.Error != null) { Error = result.Error; PendingEmail = updates.PendingEmail(actor, Owner); return Page(); }
            HttpContext.Session.SetString("SecurityStamp", result.Stamp!.Value.ToString()); HttpContext.Session.Remove(OwnerKey);
            TempData["EmailUpdateSuccess"] = "Verification success. Your registered email has been updated.";
            return RedirectToPage("/MyProfile");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { Failure(ex); PendingEmail = updates.PendingEmail(actor, Owner); return Page(); }
        finally { CurrentPassword = Code = null; ModelState.Remove(nameof(CurrentPassword)); ModelState.Remove(nameof(Code)); }
    }
    public async Task<IActionResult> OnPostCancelAsync()
    {
        var actor = await Load(); if (actor == null) return RedirectToPage("/Login");
        await updates.Cancel(actor, Owner); HttpContext.Session.Remove(OwnerKey); return RedirectToPage();
    }
    private void Failure(Exception ex) { logger.LogWarning("Email update failed ({Type}).", ex.GetType().Name); Error = "Email update is temporarily unavailable. Try again later."; }
}
