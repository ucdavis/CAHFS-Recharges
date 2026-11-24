namespace CAHFS_Recharges.Models.Options
{
    /// Microsoft Entra ID (OpenID Connect) settings, bound from the "EntraId" configuration section
    /// (AWS SSM /Shared/EntraId/* plus optional appsettings). Public client: no secret.
    public class EntraIdSettings
    {
        public const string SectionName = "EntraId";

        private string? _tenantId;
        private string? _clientId;

        public string? TenantId
        {
            get => _tenantId;
            set => _tenantId = value?.Trim();
        }

        public string? ClientId
        {
            get => _clientId;
            set => _clientId = value?.Trim();
        }

        public string CallbackPath { get; set; } = "/signin-entra";

        public string SignedOutCallbackPath { get; set; } = "/signout-entra";

        /// Claim carrying campus Kerberos id. Never fall back to preferred_username.
        public string LoginIdClaim { get; set; } = "onpremisessamaccountname";

        public bool StripEmailDomain { get; set; } = true;

        /// Sent as domain_hint so campus users skip Microsoft home-realm discovery.
        public string DomainHint { get; set; } = "ucdavis.edu";

        public string Authority => $"https://login.microsoftonline.com/{TenantId}/v2.0";

        /// App-specific discovery (required when a claims-mapping policy is on the enterprise app).
        public string MetadataAddress =>
            $"{Authority}/.well-known/openid-configuration?appid={ClientId}";

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(TenantId)
            && Guid.TryParseExact(ClientId, "D", out _);
    }
}
