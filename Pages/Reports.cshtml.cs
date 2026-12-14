using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace QMSApplication.Pages;

public class ReportsModel : PageModel
{
    public void OnGet() { }

    // The former CSV export endpoint is retired. Never return report data.
    public IActionResult OnGetExport() => NotFound();
}
