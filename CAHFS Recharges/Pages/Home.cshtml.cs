using CAHFS_Recharges.Models;
using CAHFS_Recharges.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Security.Claims;

namespace CAHFS_Recharges.Pages
{
    [Authorize]
    public class HomeModel : PageModel
    {
        private readonly IIntegrationContextService _integrationService;

        public string FirstName
        {
            get
            {
                var givenName = User.FindFirst(ClaimTypes.GivenName)?.Value
                    ?? User.FindFirst("givenName")?.Value;
                if (!string.IsNullOrWhiteSpace(givenName))
                    return givenName;

                return User.Identity?.Name ?? "User";
            }
        }

        public HomeModel(IIntegrationContextService integrationService)
        {
            _integrationService = integrationService;
        }

        public void OnGet()
        {
            // Home page just displays integration selection
        }

        public IActionResult OnPostSelectIntegration(string integration, string? family)
        {
            if (!IntegrationTypeExtensions.TryParse(integration, out var integrationType))
            {
                return RedirectToPage();
            }

            if (!ProductFamilyExtensions.TryParse(family, out var productFamily))
                productFamily = ProductFamily.AE;

            if (productFamily == ProductFamily.Hiwu)
                integrationType = IntegrationType.EQUINE;

            _integrationService.SetIntegrationCookie(HttpContext, integrationType);
            _integrationService.SetProductFamilyCookie(HttpContext, productFamily);

            var pathBase = HttpContext.Request.PathBase.Value ?? "";
            var redirectUrl = pathBase + IntegrationLinkHelper.GetDefaultLandingPage(integrationType, productFamily);
            return Redirect(redirectUrl);
        }
    }
}
