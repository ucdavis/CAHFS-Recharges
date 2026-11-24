using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime.CredentialManagement;
using CAHFS_Recharges.Authorization;
using CAHFS_Recharges.Data;
using CAHFS_Recharges.Middleware;
using CAHFS_Recharges.Models;
using CAHFS_Recharges.Models.Options;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;
using CAHFS_Recharges.Services;
using CAHFS_Recharges.Hiwu;
using CAHFS_Recharges.Services.Lockbox;
using Hangfire;
using Hangfire.SqlServer;
using Joonasw.AspNetCore.SecurityHeaders;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using NLog;
using NLog.Web;
using Quartz;
using System.Security.Claims;
using System.Xml.Linq;

var builder = WebApplication.CreateBuilder(args);

// DoS / request-parsing hardening (defense-in-depth for form-body and oversized request abuse).
// CVE-2026-114149 (multipart header DoS) also requires ASP.NET Core runtime ≥ 9.0.23 (or matching patched band).
const long MaxRequestBodyBytes = 10L * 1024 * 1024; // 10 MB
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
    options.Limits.MaxRequestLineSize = 8 * 1024;
    options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    options.Limits.MaxRequestHeaderCount = 100;
});
builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = MaxRequestBodyBytes;
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = MaxRequestBodyBytes;
    options.MemoryBufferThreshold = 64 * 1024;
    options.ValueCountLimit = 2048;
    options.KeyLengthLimit = 2048;
    options.ValueLengthLimit = 1024 * 1024;
});

string awsCredentialsFilePath = Directory.GetCurrentDirectory() + "\\awscredentials.xml";

// Early init of NLog to allow startup and exception logging, before host is built
var logger = NLog.LogManager.Setup().LoadConfigurationFromAppSettings().GetCurrentClassLogger();

try
{
    // Load config files and AWS parameter store
    builder.Configuration.SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
        .AddJsonFile("appsettings." + builder.Environment.EnvironmentName + ".json", optional: true, reloadOnChange: true)
        .AddEnvironmentVariables();

    if (File.Exists(awsCredentialsFilePath))
    {
        SetAwsCredentials(logger);
    }

    try
    {
        // AWS Configurations
        AWSOptions awsOptions = new()
        {
            Region = RegionEndpoint.USWest1,
            Profile = "cahfs"
        };

        builder.Configuration
            .AddSystemsManager("/" + builder.Environment.EnvironmentName, awsOptions)
            .AddSystemsManager("/Shared", awsOptions);
    }
    catch (Exception ex)
    {
        logger.Fatal("Failed to get secrets from AWS. Error: " + ex.InnerException);
    }

    // Add services to the container.
    builder.Services.AddScoped<WorkspaceAccessPageFilter>();
    builder.Services.AddRazorPages(options =>
    {
        options.Conventions.AuthorizeFolder("/", CaeiPolicies.AppUserPolicy);
        options.Conventions.AllowAnonymousToPage("/Login");
        options.Conventions.AllowAnonymousToPage("/Logout");
        options.Conventions.AllowAnonymousToPage("/Error");
        options.Conventions.AllowAnonymousToPage("/Denied");
        options.Conventions.AllowAnonymousToPage("/AccessDenied");
    })
    .AddMvcOptions(options =>
    {
        options.Filters.AddService<WorkspaceAccessPageFilter>();
    });

    builder.Host.UseNLog();

    // Cache
    builder.Services.AddDistributedMemoryCache();
    builder.Services.AddMemoryCache();

    // Session
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSession(options =>
    {
        options.IdleTimeout = TimeSpan.FromMinutes(60);
        options.Cookie.Name = ".CAHFSRecharge.Session";
        // SameAsRequest: test is often HTTP (cahfs-caei); Always blocks session cookies there.
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.IsEssential = true;
    });

    // CSRF
    builder.Services.AddAntiforgery(options =>
    {
        options.HeaderName = "X-CSRF-TOKEN";
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.Name = "CAHFSRecharge.Antiforgery";
    });

    // Entra ID settings (SSM /Shared/EntraId/* → EntraId:TenantId / ClientId)
    builder.Services.Configure<EntraIdSettings>(
        builder.Configuration.GetSection(EntraIdSettings.SectionName));
    var entraIdSettings = builder.Configuration.GetSection(EntraIdSettings.SectionName).Get<EntraIdSettings>()
        ?? new EntraIdSettings();

    // Shared app cookie + Entra OIDC (same cookie shape as former CAS SignIn)
    var authenticationBuilder = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options =>
        {
            options.Cookie.Name = HttpHelper.AuthCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.LoginPath = new PathString("/Login");
            options.AccessDeniedPath = new PathString("/AccessDenied");
            options.ExpireTimeSpan = TimeSpan.FromHours(12);
        });

    if (entraIdSettings.IsConfigured)
    {
        AddEntraIdAuthentication(authenticationBuilder, entraIdSettings);
    }
    else
    {
        logger.Fatal("Entra ID is not configured (need /Shared/EntraId/TenantId and ClientId). Sign-in will not work until those SSM parameters are readable.");
    }

    // AWS / appsettings Authorization contract (Admins, Operators, Viewers, ProductFamilies, Labs)
    builder.Services.Configure<CaeiAuthorizationOptions>(
        builder.Configuration.GetSection(CaeiAuthorizationOptions.SectionName));

    builder.Services.AddSingleton<ICaeiRoleResolver, CaeiRoleResolver>();
    builder.Services.AddSingleton<ICaeiCapabilityService, CaeiCapabilityService>();
    builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, CaeiAuthorizationMiddlewareResultHandler>();

    // Authorization policies
    builder.Services.AddAuthorization(options =>
    {
        // Legacy policy name (AuthenticationMethod is now EntraId)
        options.AddPolicy("CAHFSUser", policy =>
            policy.RequireClaim(ClaimTypes.AuthenticationMethod, EntraIdClaimMapper.AuthenticationMethod));

        // Layer 0: must be on Admins, Operators, or Viewers (fail closed — no implicit Viewer)
        options.AddPolicy(CaeiPolicies.AppUserPolicy, policy =>
            policy.RequireAuthenticatedUser()
                  .RequireClaim(ClaimTypes.AuthenticationMethod, EntraIdClaimMapper.AuthenticationMethod)
                  .AddRequirements(new RoleRequirement(CaeiRoles.Viewer)));

        // CAEI role-based policies
        options.AddPolicy(CaeiPolicies.ViewerPolicy, policy =>
            policy.RequireAuthenticatedUser()
                  .AddRequirements(new RoleRequirement(CaeiRoles.Viewer)));

        options.AddPolicy(CaeiPolicies.OperatorPolicy, policy =>
            policy.RequireAuthenticatedUser()
                  .AddRequirements(new RoleRequirement(CaeiRoles.Operator)));

        options.AddPolicy(CaeiPolicies.AdminPolicy, policy =>
            policy.RequireAuthenticatedUser()
                  .AddRequirements(new RoleRequirement(CaeiRoles.Admin)));

        options.DefaultPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireClaim(ClaimTypes.AuthenticationMethod, EntraIdClaimMapper.AuthenticationMethod)
            .AddRequirements(new RoleRequirement(CaeiRoles.Viewer))
            .Build();
    });

    // Role-based authorization handler (uses ICaeiRoleResolver)
    builder.Services.AddSingleton<IAuthorizationHandler, ConfigBasedRoleHandler>();

    // CSP nonces
    builder.Services.AddCsp(nonceByteAmount: 32);

    // HSTS
    builder.Services.AddHsts(options =>
    {
        options.Preload = false;
        options.IncludeSubDomains = false;
        options.MaxAge = TimeSpan.FromHours(1);
        options.ExcludedHosts.Add("ucdavis.edu");
        options.ExcludedHosts.Add("vetmed.ucdavis.edu");
    });

    // DbContexts
    builder.Services.AddDbContext<FinancialContext>();
    builder.Services.AddDbContext<StarLIMSContext>();
    builder.Services.AddDbContext<EquineFinancialContext>(options =>
        options.UseSqlServer(builder.Configuration.GetConnectionString("EquineFinancialDb")));
    builder.Services.AddDbContext<CahfsIntegrationsContext>(options =>
        options.UseSqlServer(builder.Configuration.GetConnectionString(CahfsIntegrationsContext.ConnectionStringName)));

    // StarLIMS write-back
    builder.Services.AddScoped<StarLimsCoaWritebackService>();

    // Data Protection
    builder.Services.AddDataProtection();

    // Quartz setup (kept as-is)
    builder.Services.AddQuartz(q =>
    {
        // optional quartz settings
    });
    builder.Services.AddQuartzHostedService(q =>
    {
        q.AwaitApplicationStarted = true;
        q.WaitForJobsToComplete = true;
    });

    
    // AE HTTP Trace Store 
    builder.Services.AddSingleton<IAeHttpTraceStore, AeHttpTraceStore>();

    // Hangfire setup
    var hangfireEnabled = builder.Configuration.GetValue<bool?>("Hangfire:Enabled") ?? true;
    TimeZoneInfo? hangfireTz = null;

    if (hangfireEnabled)
    {
        // Prefer standard ConnectionStrings lookup; fallback to direct key lookup for Parameter Store mappings
        var hangfireConn =
            builder.Configuration.GetConnectionString("HangfireDb")
            ?? builder.Configuration["ConnectionStrings:HangfireDb"];

        if (string.IsNullOrWhiteSpace(hangfireConn))
        {
            throw new Exception("Hangfire is enabled but ConnectionStrings:HangfireDb is missing/empty (check AWS Parameter Store mapping).");
        }

        var prepareSchema = builder.Configuration.GetValue<bool?>("Hangfire:PrepareSchemaIfNecessary") ?? false;

        builder.Services.AddHangfire(hf =>
            hf.SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
              .UseSimpleAssemblyNameTypeSerializer()
              .UseRecommendedSerializerSettings()
              .UseSqlServerStorage(hangfireConn, new SqlServerStorageOptions
              {
                  PrepareSchemaIfNecessary = prepareSchema,
                  CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                  SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
                  QueuePollInterval = TimeSpan.FromSeconds(15),
                  UseRecommendedIsolationLevel = true,
                  DisableGlobalLocks = true
              })
        );

        builder.Services.AddHangfireServer();
        builder.Services.AddScoped<HangfireJobs>();

        // Timezone for recurring jobs
        var tzId = builder.Configuration.GetValue<string>("Hangfire:TimeZone") ?? "America/Los_Angeles";
        hangfireTz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
    }

    // Aggie Enterprise client + services
    builder.Services.AddSingleton<ITokenService, TokenService>();
    builder.Services.AddTransient<AuthorizationMessageHandler>();

    builder.Services
        .AddAggieEnterpriseClient()
        .ConfigureHttpClient((sp, client) =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var baseUrl = config.GetSection("AggieEnterprise").GetValue<string>("BaseUrl") ?? "";
            client.BaseAddress = new Uri(baseUrl);

            // Optional
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(
                new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        },
        clientBuilder =>
        {
            // IMPORTANT: this is IHttpClientBuilder here, so AddHttpMessageHandler works
            clientBuilder.AddHttpMessageHandler<AuthorizationMessageHandler>();
        });


    // CAHFS Services

    // BofA Lockbox — appsettings "Lockbox" + SFTP secrets from /{Environment}/Credentials/LockBoxUsername|LockBoxPassword (flat, like AE)
    builder.Services.Configure<LockboxOptions>(builder.Configuration.GetSection(LockboxOptions.SectionName));
    builder.Services.AddSingleton<IPostConfigureOptions<LockboxOptions>, LockboxOptionsConfiguration>();
    builder.Services.AddScoped<LockboxSftpClient>();
    builder.Services.AddScoped<LockboxMissingFileAlertService>();
    builder.Services.AddScoped<LockboxSftpIngestService>();
    builder.Services.AddScoped<LockboxFileProcessService>();
    builder.Services.AddScoped<LockboxReadService>();

    // HIWU SFTP connection from /{Environment}/Credentials/HIWU_SFTP. No host or secret in appsettings.
    builder.Services.Configure<HiwuOptions>(builder.Configuration.GetSection(HiwuOptions.SectionName));
    builder.Services.AddSingleton<IPostConfigureOptions<HiwuOptions>, HiwuOptionsConfiguration>();
    builder.Services.AddSingleton<HiwuManifestParser>();
    builder.Services.AddScoped<HiwuSftpClient>();
    builder.Services.AddScoped<HiwuSftpIngestService>();
    builder.Services.AddScoped<IHiwuFileRepository, HiwuFileRepository>();
    builder.Services.AddScoped<HiwuReadService>();
    builder.Services.AddHttpClient(HiwuCoflClient.HttpClientName, (sp, client) =>
    {
        var seconds = sp.GetRequiredService<IOptions<HiwuOptions>>().Value.ConnectTimeoutSeconds;
        client.Timeout = TimeSpan.FromSeconds(seconds > 0 ? seconds : 30);
    });
    builder.Services.AddSingleton<HiwuCoflClient>();
    builder.Services.AddSingleton<HiwuCoflCatalogCache>();
    builder.Services.AddSingleton<HiwuCoflOrderService>();
    builder.Services.AddScoped<HiwuCoflFileOrderService>();
    builder.Services.AddScoped<HiwuResultsReportService>();

    // Integration Context
    builder.Services.AddScoped<IIntegrationContextService, IntegrationContextService>();

    // Integration DbContext Resolver (for unified services)
    builder.Services.AddScoped<IIntegrationDbResolver, IntegrationDbResolver>();

    // COA Validation
    builder.Services.AddScoped<StagingCoaValidationService>();

    // Ready to Send Gatekeeper (unified for CAHFS + EQUINE via IIntegrationDbResolver)
    builder.Services.AddScoped<AggieEnterpriseSendGatekeeper>();

    // Journal creation and Upload service (unified for CAHFS + EQUINE via IIntegrationDbResolver)
    builder.Services.AddScoped<AggieEnterpriseJournalUploadService>();

    var app = builder.Build();

    // Configure integration link helper (route-based vs legacy pages)
    // Set "CAEI:UseRouteBased" in appsettings.json to false to use legacy pages
    IntegrationLinkHelper.Configure(builder.Configuration);

    // CSP (script isolation via self + nonces; frames denied)
    app.UseCsp(csp =>
    {
        csp.AllowScripts
            .FromSelf()
            .AddNonce()
            .AllowUnsafeEval();

        csp.AllowFrames.FromNowhere();
        csp.AllowFonts
            .FromSelf()
            .From("https://fonts.gstatic.com");
        csp.AllowFraming.FromNowhere();

        csp.AllowImages
            .FromSelf()
            .From("data:")
            .From("https://www.google-analytics.com")
            .From("*.ucdavis.edu")
            .From("*.vetmed.ucdavis.edu");

        csp.AllowPlugins.FromNowhere();

        csp.AllowStyles
            .FromSelf()
            .From("https://fonts.googleapis.com")
            .AllowUnsafeInline();
    });

    // Complementary browser hardening (CSP already sets frame-ancestors)
    app.Use(async (context, next) =>
    {
        var headers = context.Response.Headers;
        headers.TryAdd("X-Content-Type-Options", "nosniff");
        headers.TryAdd("X-Frame-Options", "DENY");
        headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
        headers.TryAdd("Permissions-Policy", "geolocation=(), microphone=(), camera=()");
        await next();
    });

    // PathBase: when hosted under a virtual directory (e.g. IIS /caei-test), set in appsettings.{Environment}.json
    var pathBase = builder.Configuration.GetValue<string>("PathBase");
    if (!string.IsNullOrWhiteSpace(pathBase))
    {
        pathBase = pathBase.TrimEnd('/');
        if (pathBase.Length > 0)
            app.UsePathBase(pathBase);
    }

    // Pipeline — never leak exception details outside Development
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error");
        app.UseHsts();
        // app.UseHttpsRedirection();
    }
    else
    {
        app.UseDeveloperExceptionPage();
    }

    app.UseStaticFiles();
    app.UseRouting();

    app.UseCookiePolicy();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseSession();

    // Redirect legacy URLs to route-based so old bookmarks do not 404 (Phase 2)
    app.UseMiddleware<LegacyIntegrationRedirectMiddleware>();

    app.MapRazorPages();

    // Setup HTTP Helper
    HttpHelper.Configure(app.Services.GetService<IMemoryCache>(),
        app.Services.GetService<IConfiguration>(),
        app.Environment,
        app.Services.GetService<IHttpContextAccessor>(),
        app.Services.GetService<IAuthorizationService>(),
        app.Services.GetService<IDataProtectionProvider>());

    // Hangfire dashboard + recurring jobs
    if (hangfireEnabled)
    {
        // Dashboard (middleware). Auth is enforced by your HangfireAuthorizationFilter + global auth middleware.
        app.UseHangfireDashboard("/hangfire", new Hangfire.DashboardOptions
        {
            // Must include PathBase (e.g. /caei/Home); empty PathBase breaks IIS virtual-directory "Back to site".
            AppPath = string.IsNullOrEmpty(pathBase) ? "/Home" : pathBase + "/Home",
            Authorization = new Hangfire.Dashboard.IDashboardAuthorizationFilter[]
            {
                new CAHFS_Recharges.Services.HangfireAuthorizationFilter()
            }
        });

        var hangCronDaily = builder.Configuration.GetValue<string>("Hangfire:CronDaily") ?? "0 2 * * *";
        var hangCronStatusPoll = builder.Configuration.GetValue<string>("Hangfire:CronStatusPoll") ?? "*/15 * * * *";
        var tz = hangfireTz ?? TimeZoneInfo.Local;

        RecurringJob.AddOrUpdate<HangfireJobs>(
            "DailyCoaValidation",
            job => job.ValidatePendingCoasJob(),
            hangCronDaily,
            new RecurringJobOptions { TimeZone = tz });

        RecurringJob.AddOrUpdate<HangfireJobs>(
            "PollPendingAeStatuses",
            job => job.PollPendingAeStatusesJob(),
            hangCronStatusPoll,
            new RecurringJobOptions { TimeZone = tz });

        // AE send is manual in the UI — drop any leftover Wednesday auto-send schedule
        RecurringJob.RemoveIfExists("WednesdaySendLastWeek");

        // Fail closed: missing/null Lockbox:Enabled must not schedule ingest/process in Production.
        var lockboxEnabled = builder.Configuration.GetValue<bool?>("Lockbox:Enabled") ?? false;
        if (lockboxEnabled)
        {
            var lockboxCron = builder.Configuration.GetValue<string>("Lockbox:CronDaily") ?? "0 3 * * *";
            var lockboxTzId = builder.Configuration.GetValue<string>("Lockbox:TimeZone");
            TimeZoneInfo lockboxTz;
            try
            {
                lockboxTz = !string.IsNullOrWhiteSpace(lockboxTzId)
                    ? TimeZoneInfo.FindSystemTimeZoneById(lockboxTzId!)
                    : tz;
            }
            catch
            {
                lockboxTz = tz;
            }

            RecurringJob.AddOrUpdate<HangfireJobs>(
                "LockboxDailyIngest",
                job => job.IngestLockboxFilesJob(),
                lockboxCron,
                new RecurringJobOptions { TimeZone = lockboxTz });

            var lockboxProcessCron = builder.Configuration.GetValue<string>("Lockbox:CronProcess") ?? "15 3 * * *";
            RecurringJob.AddOrUpdate<HangfireJobs>(
                "LockboxProcessFiles",
                job => job.ProcessLockboxFilesJob(),
                lockboxProcessCron,
                new RecurringJobOptions { TimeZone = lockboxTz });
        }
        else
        {
            RecurringJob.RemoveIfExists("LockboxDailyIngest");
            RecurringJob.RemoveIfExists("LockboxProcessFiles");
        }

        var hiwuEnabled = builder.Configuration.GetValue<bool?>("Hiwu:Enabled") ?? false;
        if (hiwuEnabled)
        {
            var hiwuCron = builder.Configuration.GetValue<string>("Hiwu:CronDaily") ?? "0 3 * * *";
            var hiwuTzId = builder.Configuration.GetValue<string>("Hiwu:TimeZone");
            TimeZoneInfo hiwuTz;
            try
            {
                hiwuTz = !string.IsNullOrWhiteSpace(hiwuTzId)
                    ? TimeZoneInfo.FindSystemTimeZoneById(hiwuTzId!)
                    : tz;
            }
            catch
            {
                hiwuTz = tz;
            }

            RecurringJob.AddOrUpdate<HangfireJobs>(
                "HiwuDailyIngest",
                job => job.IngestHiwuFilesJob(),
                hiwuCron,
                new RecurringJobOptions { TimeZone = hiwuTz });
        }
        else
        {
            RecurringJob.RemoveIfExists("HiwuDailyIngest");
        }
    }

    app.Run();
}
catch (Exception exception)
{
    logger.Fatal(exception, "Stopped program because of exception");
    throw;
}
finally
{
    NLog.LogManager.Shutdown();
}

/// Register Entra OpenID Connect. Signs into the shared app cookie; OnTokenValidated maps
/// onpremisessamaccountname → Kerberos claims the rest of CAEI already expects.
void AddEntraIdAuthentication(AuthenticationBuilder authenticationBuilder, EntraIdSettings settings)
{
    authenticationBuilder.AddOpenIdConnect(EntraIdClaimMapper.AuthenticationScheme, options =>
    {
        options.Authority = settings.Authority;
        options.MetadataAddress = settings.MetadataAddress;
        options.ClientId = settings.ClientId;

        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.ResponseMode = OpenIdConnectResponseMode.FormPost;

        options.CallbackPath = new PathString(settings.CallbackPath);
        options.SignedOutCallbackPath = new PathString(settings.SignedOutCallbackPath);
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;

        options.SaveTokens = false;
        // Profile first name often arrives from UserInfo, not the ID token alone.
        options.GetClaimsFromUserInfoEndpoint = true;
        options.MapInboundClaims = false;

        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");

        options.Events = new OpenIdConnectEvents
        {
            OnTokenValidated = context =>
            {
                var loginId = EntraIdClaimMapper.ResolveLoginId(context.Principal, settings);
                if (string.IsNullOrWhiteSpace(loginId))
                {
                    var received = string.Join(", ", context.Principal?.Claims.Select(c => c.Type) ?? []);
                    logger.Warn(
                        "Entra ID login rejected: no Kerberos claim '{0}'. Claims: {1}",
                        settings.LoginIdClaim,
                        received);
                    context.Fail("Entra ID token did not contain a usable campus login id.");
                    return Task.CompletedTask;
                }

                var givenName = EntraIdClaimMapper.ResolveGivenName(context.Principal);
                var sessionId = context.Principal?.FindFirst(EntraIdClaimMapper.SessionIdClaimType)?.Value;
                var loginHint = context.Principal?.FindFirst(EntraIdClaimMapper.LoginHintClaimType)?.Value;

                context.Principal = EntraIdClaimMapper.BuildPrincipal(
                    loginId,
                    DateTime.Now,
                    givenName,
                    sessionId,
                    loginHint);

                return Task.CompletedTask;
            },

            OnRedirectToIdentityProvider = context =>
            {
                if (!string.IsNullOrWhiteSpace(settings.DomainHint)
                    && !string.Equals(context.ProtocolMessage.Prompt, "select_account", StringComparison.Ordinal))
                {
                    context.ProtocolMessage.DomainHint = settings.DomainHint;
                }

                return Task.CompletedTask;
            },

            OnRedirectToIdentityProviderForSignOut = context =>
            {
                if (context.Properties.Items.TryGetValue(EntraIdClaimMapper.LogoutHintPropertyKey, out var logoutHint)
                    && !string.IsNullOrWhiteSpace(logoutHint))
                {
                    context.ProtocolMessage.SetParameter("logout_hint", logoutHint);
                }

                return Task.CompletedTask;
            },

            OnRemoteFailure = context =>
            {
                logger.Warn(
                    context.Failure,
                    "Entra ID remote authentication failure: {0}",
                    context.Failure?.Message);
                context.Response.Redirect(context.Request.PathBase + "/Login");
                context.HandleResponse();
                return Task.CompletedTask;
            }
        };
    });
}

/// Try and parse the AWS credentials XML file and store it in the encrypted JSON
void SetAwsCredentials(Logger logger)
{
    XElement xAwsCredentials = XElement.Load(awsCredentialsFilePath, LoadOptions.None);

    if (!string.IsNullOrWhiteSpace(xAwsCredentials?.Element("AccessKeyId")?.Value) &&
        !string.IsNullOrWhiteSpace(xAwsCredentials?.Element("SecretAccessKey")?.Value))
    {
        var options = new CredentialProfileOptions
        {
            AccessKey = xAwsCredentials?.Element("AccessKeyId")?.Value.Trim(),
            SecretKey = xAwsCredentials?.Element("SecretAccessKey")?.Value.Trim()
        };

        var profile = new CredentialProfile("cahfs", options);

        if (!string.IsNullOrWhiteSpace(xAwsCredentials?.Element("RegionEndpoint")?.Value) &&
            xAwsCredentials?.Element("RegionEndpoint") != null)
        {
#pragma warning disable CS8604
            profile.Region = typeof(Amazon.RegionEndpoint)
                .GetField(xAwsCredentials?.Element("RegionEndpoint")?.Value)?
                .GetValue(null) as Amazon.RegionEndpoint;
#pragma warning restore CS8604
        }
        else
        {
            profile.Region = Amazon.RegionEndpoint.USWest1;
        }
        var netSDKFile = new NetSDKCredentialsFile();
        netSDKFile.RegisterProfile(profile);

        try
        {
            File.Delete(awsCredentialsFilePath);
        }
        catch
        {
            logger.Error($"COULD NOT DELETE THE AWS CREDENTIALS XML FILE (\"{awsCredentialsFilePath}\"). The file will need to be deleted manually.");
        }
    }
    else
    {
        throw new FormatException($"Could not parse AWS Credentials File: \"{awsCredentialsFilePath}\". AccessKeyId and/or SecretAccessKey are blank.");
    }
}
