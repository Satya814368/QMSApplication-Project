using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using QMSApplication.Security;
namespace QMSApplication.Pages;
public class VerifyPasswordOtpModel(PasswordRecoveryOtpService otp, ILogger<VerifyPasswordOtpModel> logger) : PageModel
{
    [BindProperty] public string? Code { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? ConfirmPassword { get; set; }
    public bool Verified { get; private set; }
    public bool Denied { get; private set; }
    public bool Done { get; private set; }
    private void NoCache() { Response.Headers["Cache-Control"] = "no-store"; Response.Headers["Referrer-Policy"] = "no-referrer"; }
    private bool HasRequest(out Guid id, out string owner)
    {
        owner = HttpContext.Session.GetString(PasswordRecoveryOtpService.SessionOwner) ?? "";
        return Guid.TryParse(HttpContext.Session.GetString(PasswordRecoveryOtpService.SessionChallenge), out id) && owner.Length >= 40;
    }
    public async Task<IActionResult> OnGetAsync()
    {
        NoCache(); if (!HasRequest(out var id, out var owner)) return RedirectToPage("/forgotpassword");
        Verified = await otp.IsVerified(id, owner); return Page();
    }
    public async Task<IActionResult> OnPostVerifyAsync()
    {
        NoCache(); if (!HasRequest(out var id, out var owner)) return RedirectToPage("/forgotpassword");
        try
        {
            if (await otp.IsVerified(id, owner)) return RedirectToPage();
            var error = await otp.Verify(id, owner, Code ?? "");
            if (error != null) { Denied = true; ModelState.AddModelError("", error); return Page(); }
            return RedirectToPage();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { Failure(ex); Denied = true; return Page(); }
        finally { ClearSecrets(); }
    }
    public async Task<IActionResult> OnPostResetAsync()
    {
        NoCache(); if (!HasRequest(out var id, out var owner)) return RedirectToPage("/forgotpassword");
        try
        {
            Verified = await otp.IsVerified(id, owner);
            if (!Verified) { Denied = true; ModelState.AddModelError("", "Verify your OTP before setting a new password."); return Page(); }
            if (Password == null || Password.Length is < 12 or > 128 || Password != ConfirmPassword)
            { ModelState.AddModelError("", "Passwords must match and contain 12 to 128 characters."); return Page(); }
            var error = await otp.ResetVerified(id, owner, Password, ConfirmPassword!);
            if (error != null) { ModelState.AddModelError("", error); Verified = await otp.IsVerified(id, owner); Denied = !Verified; return Page(); }
            HttpContext.Session.Clear(); Done = true; Verified = false; return Page();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException) { Failure(ex); return Page(); }
        finally { ClearSecrets(); }
    }
    // Old combined posts must not bypass the separate verification step.
    public IActionResult OnPost() => RedirectToPage();
    private void ClearSecrets()
    {
        Password = ConfirmPassword = Code = null;
        foreach (var key in new[] { nameof(Password), nameof(ConfirmPassword), nameof(Code) }) ModelState.Remove(key);
    }
    private void Failure(Exception ex)
    {
        logger.LogWarning("Password recovery database operation failed ({FailureType}).", ex.GetType().Name);
        ModelState.AddModelError("", "Password recovery is temporarily unavailable. Contact the administrator.");
    }
}
