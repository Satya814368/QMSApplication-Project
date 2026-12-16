using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace QMSApplication.Pages;

public class ReportsModel(QMSApplication.Models.QMSPortalDbContext db) : PageModel
{
    public async Task<IActionResult> OnGetAsync()
    {
        var actor = await new QMSApplication.Security.AccessService(db).Current(HttpContext);
        if (actor == null) return RedirectToPage("/Login");
        if (QMSApplication.Data.TeamSetupService.Role(actor.Role) is not ("Admin" or "Manager"))
            return RedirectToPage("/AccessDenied");
        return Page();
    }

    // The former CSV export endpoint is retired. Never return report data.
    public IActionResult OnGetExport() => NotFound();
}
