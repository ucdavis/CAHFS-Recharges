using CAHFS_Recharges.Authorization;
using CAHFS_Recharges.Models;
using CAHFS_Recharges.Models.Options;
using CAHFS_Recharges.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace CAHFS_Recharges.Pages
{
    /// Clears the CAEI auth session and signs out of Microsoft Entra ID.
    [AllowAnonymous]
    public class LogoutModel : PageModel
    {
        private readonly IIntegrationContextService _integrationContext;
        private readonly EntraIdSettings _entraIdSettings;

        public LogoutModel(
            IIntegrationContextService integrationContext,
            IOptions<EntraIdSettings> entraIdOptions)
        {
            _integrationContext = integrationContext;
            _entraIdSettings = entraIdOptions.Value;
        }

        [BindProperty(SupportsGet = true)]
        public string? ReturnUrl { get; set; }

        public async Task<IActionResult> OnGetAsync()
        {
            var loginHint = User.FindFirst(EntraIdClaimMapper.LoginHintClaimType)?.Value;
            var postLogoutRedirect = HttpHelper.WithPathBase(Request, "/Login?SignedOut=true");

            _integrationContext.ClearIntegrationCookie(HttpContext);
            _integrationContext.ClearProductFamilyCookie(HttpContext);

            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            HttpHelper.ExpireAuthCookie(Response, Request);

            if (!_entraIdSettings.IsConfigured)
                return RedirectToPage("/Login", new { SignedOut = true, ReturnUrl = GetSafeReturnUrl() });

            var props = new AuthenticationProperties
            {
                RedirectUri = postLogoutRedirect
            };

            if (!string.IsNullOrWhiteSpace(loginHint))
                props.Items[EntraIdClaimMapper.LogoutHintPropertyKey] = loginHint;

            return SignOut(props, CookieAuthenticationDefaults.AuthenticationScheme, EntraIdClaimMapper.AuthenticationScheme);
        }

        private string GetSafeReturnUrl()
        {
            if (!string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl))
                return HttpHelper.WithPathBase(Request, ReturnUrl);

            if (!string.IsNullOrEmpty(Request.Query["ReturnUrl"]) && Url.IsLocalUrl(Request.Query["ReturnUrl"]))
                return HttpHelper.WithPathBase(Request, Request.Query["ReturnUrl"].ToString());

            return HttpHelper.WithPathBase(Request, "/Home");
        }
    }
}
