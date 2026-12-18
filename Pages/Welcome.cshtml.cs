using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using QMSApplication.Security;

namespace QMSApplication.Pages
{
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class WelcomeModel : PageModel
    {
        public string? Username { get; private set; }

        public IActionResult OnGet()
        {
            if (HttpContext.Session.GetString(AccessPageFilter.WelcomeCompletedKey) == "true")
                return RedirectToPage("/Dashboard");

            Username = HttpContext.Session.GetString("LoggedInUser") ?? HttpContext.Session.GetString("Username");
            return Page();
        }

        public IActionResult OnPostContinue()
        {
            HttpContext.Session.SetString(AccessPageFilter.WelcomeCompletedKey, "true");
            return RedirectToPage("/Dashboard");
        }

        public IActionResult OnPostLogout()
        {
            HttpContext.Session.Clear();
            return RedirectToPage("/Login");
        }
    }
}
