using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TimesheetAutofill.Web.Pages;

/// <summary>Asks for APP_ACCESS_KEY, so that a hosted copy is only open to its owner.</summary>
public class UnlockModel(AppSettings settings) : PageModel
{
    [BindProperty] public string? Key { get; set; }

    public string? Error { get; private set; }

    public async Task<IActionResult> OnPostAsync()
    {
        // Compared as hashes in constant time, so the answer's timing gives nothing away.
        if (settings.AccessKey is not null && !CryptographicOperations.FixedTimeEquals(Hash(Key ?? ""), Hash(settings.AccessKey)))
        {
            Error = "That is not the access key.";
            return Page();
        }

        await HttpContext.SignInAsync(new ClaimsPrincipal(
            new ClaimsIdentity([], CookieAuthenticationDefaults.AuthenticationScheme)));
        return RedirectToPage("/Index");
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}
