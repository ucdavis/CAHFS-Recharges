using System.Security.Claims;
using CAHFS_Recharges.Models.Options;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.IdentityModel.JsonWebTokens;

namespace CAHFS_Recharges.Authorization
{
    /// Translates an Entra ID principal into the claim shape CAEI previously minted from CAS
    /// (bare Kerberos Name + AuthenticationMethod), so SSM allowlists keep working.
    public static class EntraIdClaimMapper
    {
        public const string AuthenticationScheme = "EntraId";

        public const string AuthenticationMethod = "EntraId";

        public const string SessionIdClaimType = JwtRegisteredClaimNames.Sid;

        public const string LoginHintClaimType = "login_hint";

        public const string LogoutHintPropertyKey = "caei:logout_hint";

        /// Resolves bare Kerberos login id from the configured claim only.
        /// No preferred_username / UPN / email fallback (campus email alias ≠ Kerberos).
        public static string? ResolveLoginId(ClaimsPrincipal? principal, EntraIdSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            if (principal == null)
                return null;

            var raw = FirstNonEmptyClaim(principal, settings.LoginIdClaim);
            if (raw == null)
                return null;

            var loginId = raw.Trim();

            if (settings.StripEmailDomain)
            {
                var at = loginId.IndexOf('@', StringComparison.Ordinal);
                if (at == 0)
                    return null;
                if (at > 0)
                    loginId = loginId[..at];
            }

            if (string.IsNullOrWhiteSpace(loginId))
                return null;

            return loginId.ToLowerInvariant();
        }

        /// First name for Home/header display. Matches former CAS givenName claim.
        /// Prefer given_name; fall back to the first word of the Entra name claim.
        public static string? ResolveGivenName(ClaimsPrincipal? principal)
        {
            if (principal == null)
                return null;

            var given = FirstNonEmptyClaim(principal, "given_name")
                ?? FirstNonEmptyClaim(principal, ClaimTypes.GivenName)
                ?? FirstNonEmptyClaim(principal, "givenName");
            if (!string.IsNullOrWhiteSpace(given))
                return given.Trim();

            var fullName = FirstNonEmptyClaim(principal, "name")
                ?? FirstNonEmptyClaim(principal, ClaimTypes.Name);
            if (string.IsNullOrWhiteSpace(fullName))
                return null;

            // Do not treat Kerberos/UPN-style values as a display first name.
            if (fullName.Contains('@', StringComparison.Ordinal) || !fullName.Contains(' ', StringComparison.Ordinal))
                return null;

            var first = fullName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
            return string.IsNullOrWhiteSpace(first) ? null : first;
        }

        public static ClaimsPrincipal BuildPrincipal(
            string loginId,
            DateTime authenticatedAt,
            string? givenName = null,
            string? sessionId = null,
            string? loginHint = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(loginId);

            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, loginId),
                new(ClaimTypes.NameIdentifier, loginId),
                new(ClaimTypes.AuthenticationMethod, AuthenticationMethod),
                new("authenticationDate", authenticatedAt.ToString("o"))
            };

            if (!string.IsNullOrWhiteSpace(givenName))
            {
                claims.Add(new Claim("givenName", givenName));
                claims.Add(new Claim(ClaimTypes.GivenName, givenName));
            }

            if (!string.IsNullOrWhiteSpace(sessionId))
                claims.Add(new Claim(SessionIdClaimType, sessionId));

            if (!string.IsNullOrWhiteSpace(loginHint))
                claims.Add(new Claim(LoginHintClaimType, loginHint));

            return new ClaimsPrincipal(
                new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        }

        private static string? FirstNonEmptyClaim(ClaimsPrincipal principal, string? claimType)
        {
            if (string.IsNullOrWhiteSpace(claimType))
                return null;

            return principal.FindAll(claimType)
                .Select(c => c.Value)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        }
    }
}
