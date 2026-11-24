using CAHFS_Recharges.Authorization;
using CAHFS_Recharges.Models;
using CAHFS_Recharges.Models.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace CAHFS_Recharges.Pages
{
    /// Branded CAEI login entry. Entra challenge runs via the Entra handler.
    [AllowAnonymous]
    public class LoginModel : PageModel
    {
        private readonly EntraIdSettings _entraIdSettings;

        public LoginModel(IOptions<EntraIdSettings> entraIdOptions)
        {
            _entraIdSettings = entraIdOptions.Value;
        }

        [BindProperty(SupportsGet = true)]
        public string? ReturnUrl { get; set; }

        [BindProperty(SupportsGet = true)]
        public bool SignedOut { get; set; }

        public bool EntraConfigured => _entraIdSettings.IsConfigured;

        public async Task<IActionResult> OnGetAsync()
        {
            if (SignedOut)
            {
                await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                HttpHelper.ExpireAuthCookie(Response, Request);
            }
            else if (User.Identity?.IsAuthenticated == true)
            {
                return LocalRedirect(GetSafeAppReturnUrl());
            }

            if (string.IsNullOrEmpty(ReturnUrl))
                ReturnUrl = HttpHelper.WithPathBase(Request, "/Home");
            else if (Url.IsLocalUrl(ReturnUrl))
                ReturnUrl = HttpHelper.WithPathBase(Request, ReturnUrl);

            return Page();
        }

        /// Starts Microsoft Entra ID (OIDC) login.
        public IActionResult OnGetEntra()
        {
            if (!_entraIdSettings.IsConfigured)
                return RedirectToPage("/Login", new { ReturnUrl, SignedOut });

            if (User.Identity?.IsAuthenticated == true && !SignedOut)
                return LocalRedirect(GetSafeAppReturnUrl());

            var props = new OpenIdConnectChallengeProperties
            {
                RedirectUri = GetSafeAppReturnUrl()
            };

            if (SignedOut)
                props.Prompt = "select_account";

            return Challenge(props, EntraIdClaimMapper.AuthenticationScheme);
        }

        private string GetSafeAppReturnUrl()
        {
            if (!string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl))
                return HttpHelper.WithPathBase(Request, ReturnUrl);

            if (!string.IsNullOrEmpty(Request.Query["ReturnUrl"]) && Url.IsLocalUrl(Request.Query["ReturnUrl"]))
                return HttpHelper.WithPathBase(Request, Request.Query["ReturnUrl"].ToString());

            return HttpHelper.WithPathBase(Request, "/Home");
        }
    }
}
