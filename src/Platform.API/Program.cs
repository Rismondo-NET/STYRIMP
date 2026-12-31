using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Identity.Web;
using Platform.API.Contracts.Admin;
using Platform.API.Contracts.Autopilot;
using Platform.API.Routes;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Files;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

var stagedRestore = args.Contains("--stage-restore", StringComparer.OrdinalIgnoreCase);
if (stagedRestore && (!args.Contains("--migrate", StringComparer.OrdinalIgnoreCase) ||
    Environment.GetEnvironmentVariable("STYRIMP_STAGED_RESTORE") != "1"))
{
    Console.Error.WriteLine("Restore could not start safely. Use restore.sh from the installed version.");
    Environment.ExitCode = 1;
    return;
}

DotNetEnv.Env.Load();

var accessCommand = args.FirstOrDefault() == "--access";
var isClientSecretCommand = args.Contains("--client-secrets", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(accessCommand || isClientSecretCommand ? Array.Empty<string>() : args);
if (accessCommand || isClientSecretCommand)
{
    // Recovery only prints the CLI's safe outcome; provider/EF diagnostics must not leak through stderr.
    builder.Logging.ClearProviders();
}

var azureAdOverrides = new Dictionary<string, string?>();
var envTenantId = builder.Configuration["AZURE_AD_TENANT_ID"];
var envClientId = builder.Configuration["AZURE_AD_CLIENT_ID"];
var envClientSecret = builder.Configuration["AZURE_AD_CLIENT_SECRET"];

if (string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:TenantId"]) && !string.IsNullOrWhiteSpace(envTenantId))
{
    azureAdOverrides["AzureAd:TenantId"] = envTenantId;
}

if (string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:ClientId"]) && !string.IsNullOrWhiteSpace(envClientId))
{
    azureAdOverrides["AzureAd:ClientId"] = envClientId;
}

if (string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:ClientSecret"]) && !string.IsNullOrWhiteSpace(envClientSecret))
{
    azureAdOverrides["AzureAd:ClientSecret"] = envClientSecret;
}

if (azureAdOverrides.Count > 0)
{
    builder.Configuration.AddInMemoryCollection(azureAdOverrides);
}

builder.Services.AddSingleton(new FlytimpCredentialStore(builder.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]));
builder.Services.AddSingleton<FlytimpClient>();
builder.Services.AddSingleton<FlytimpRefresh>();
builder.Services.AddHttpClient("Flytimp", client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(FlytimpClient.Handler);
builder.Services.AddHttpClient("ClientSecretValidation", client => client.MaxResponseContentBufferSize = 1024 * 1024)
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IAppReplacementChecks, AppReplacementChecks>();
// The addresses hold customer IDs, so requests are not logged.
builder.Services.AddHttpClient("PartnerCenter").RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddSingleton<PartnerCenterTokenCache>();
builder.Services.AddScoped<IPartnerCenterAdapter, PartnerCenterAdapter>();
builder.Services.AddSingleton<EncryptedClientSecretStore>();
builder.Services.AddSingleton<AccountingTokenStore>();
builder.Services.AddSingleton<AccountingReads>();
builder.Services.AddSingleton<AccountingReaderFactory>((address, bearer, allowPrivate) => new HttpAccountingReader(address, bearer, allowPrivate));
builder.Services.AddSingleton<IRuntimeClientSecrets>(sp => sp.GetRequiredService<EncryptedClientSecretStore>());
builder.Services.AddScoped<IClientSecretValidator, ClientSecretValidator>();
builder.Services.AddScoped<IClientSecretRotationAudit, ClientSecretRotationAudit>();
builder.Services.AddScoped<ClientSecretRotationService>();
builder.Services.AddDbContext<PlatformDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<StaffMembershipProof>();

builder.Services.AddSingleton(new AccessRecordStore(builder.Configuration["ACCESS_RECORD_ROOT"] ??
    Path.Combine(AppContext.BaseDirectory, "access-record")));
builder.Services.AddScoped<ICustomerAccessHold>(sp => sp.GetRequiredService<PlatformDbContext>().Access);
builder.Services.AddScoped<CustomerIdentityService>();

if (accessCommand)
{
    using var commandHost = builder.Build();
    using var scope = commandHost.Services.CreateScope();
    var access = scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Access;
    try
    {
        var success = args switch
        {
            [_, "status" or "pause"] => await access.RunAsync(args[1], output: Console.Out),
            [_, "use-record"] => await access.RunAsync("use-record", copy: Console.OpenStandardInput(), output: Console.Out),
            [_, "open", "--all"] => await access.RunAsync("open"),
            [_, "open", "--customer", var id] when Guid.TryParse(id, out var tenant) => await access.RunAsync("open", tenant),
            _ => false
        };
        if (success) return;
    }
    catch (Exception) { /* Keep database diagnostics off the terminal. */ }
    Console.Error.WriteLine(access.Problem ?? "Could not complete the access check. Check that the database is running, then run access.sh status.");
    Environment.ExitCode = 1;
    return;
}

// Recovery is independent of OAuth and hosted jobs, including when the current sign-in secret has expired.
if (isClientSecretCommand)
{
    var commandHost = builder.Build();
    Environment.ExitCode = await ClientSecretCommand.RunAsync(args, commandHost.Services);
    return;
}

var envStorageRoot = builder.Configuration["STORAGE_ROOT"];
if (string.IsNullOrWhiteSpace(builder.Configuration["Storage:RootPath"]) && !string.IsNullOrWhiteSpace(envStorageRoot))
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:RootPath"] = envStorageRoot });
}

var azureAdSection = builder.Configuration.GetSection("AzureAd");
var tenantId = azureAdSection["TenantId"] ?? throw new InvalidOperationException("AzureAd:TenantId is required.");
var clientId = azureAdSection["ClientId"] ?? throw new InvalidOperationException("AzureAd:ClientId is required.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddMicrosoftIdentityWebApi(azureAdSection);

builder.Services.AddMspAuthentication(clientId);
if (builder.Configuration["STYRIMP_VERSION"] != "update-trial") builder.Services.AddHostedService<MspSwitchWatch>();
builder.Services.AddCustomerAuthentication(tenantId);
builder.Services.AddSingleton(new CustomerRequestLimit(TimeProvider.System));
builder.Services.AddAuthorization();
builder.Services.AddCertificateServices(builder.Configuration);
// Only successful Azure subscription reads are cached. Access is resolved on every request.
builder.Services.AddMemoryCache();

builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection("Storage"));
builder.Services.AddSingleton<IObjectStorageService, FileSystemObjectStorageService>();

var hangfireConnectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is required.");
var updateExchange = new UpdateExchange("/var/lib/styrimp/update", builder.Configuration["STYRIMP_VERSION"]);
builder.Services.AddSingleton(updateExchange);
var generalSettings = new GeneralSettingsExchange("/var/lib/styrimp/update");
builder.Services.AddSingleton(generalSettings);
if (builder.Configuration["STYRIMP_VERSION"] != "update-trial") builder.Services.AddHostedService<SettingsObserver>();
if (builder.Configuration["STYRIMP_VERSION"] != "update-trial") builder.Services.AddHostedService<UpdateObserver>();
if (!args.Contains("--update-ready") && !args.Contains("--migrate"))
    builder.Services.AddHostedService<AccessStartup>();
builder.Services.AddHangfire(config => config.UseFilter(new UpdateGuard(updateExchange, generalSettings)).UsePostgreSqlStorage(options => options.UseNpgsqlConnection(hangfireConnectionString)));

// The API hosts the background job server. Tests disable it so the host starts without a database.
var hangfireServerEnabled = !isClientSecretCommand && builder.Configuration.GetValue("Hangfire:ServerEnabled", true);
if (hangfireServerEnabled)
{
    builder.Services.AddHangfireServer();
}

builder.Services.AddSingleton<CustomerDiscoveryCache>();
builder.Services.AddScoped<IPartnerCenterDeviceDiscoveryService, PartnerCenterDeviceDiscoveryService>();
builder.Services.AddScoped<IAutopilotPartnerCenterSyncService, AutopilotPartnerCenterSyncService>();
// Local requests must remain usable without initializing a provider client.
builder.Services.AddScoped(sp => new Lazy<IPartnerCenterAdapter>(() => sp.GetRequiredService<IPartnerCenterAdapter>()));
builder.Services.AddScoped<AzureInventoryService>();
builder.Services.AddScoped<ReducibleSeatsService>();
builder.Services.AddScoped<ILicenseCommerceService, LicenseCommerceService>();
builder.Services.AddSingleton(new NotificationMail(new SmtpPasswordStore(builder.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]),
    Environment.GetEnvironmentVariable("STYRIMP_PUBLIC_URL"), hangfireServerEnabled));
builder.Services.AddSingleton<INotificationSender, SmtpNotificationSender>();
builder.Services.AddScoped<NotificationJob>();
builder.Services.AddScoped<RenewalReminderJob>();
builder.Services.AddScoped<LicenseNoticeJob>();
builder.Services.AddScoped<LicenseVerificationJob>();
builder.Services.AddScoped<DatabaseVersionCheck>();
builder.Services.AddSingleton(new WebhookStore(builder.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]));
builder.Services.AddHttpClient("Webhooks", client => client.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(FlytimpClient.Handler);
builder.Services.AddSingleton<WebhookSender>();
builder.Services.AddScoped<WebhookJob>();
builder.Services.AddSingleton<LicenseCatalog>();
builder.Services.AddScoped<PriceListImport>();
builder.Services.AddKeyedSingleton<PartnerCenterTokenCache>("azure-billing");
builder.Services.AddHttpClient<AzureBillingClient>().RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<AzureCostJob>();
builder.Services.AddScoped<PartnerInvoiceJob>();
builder.Services.AddScoped<EstimateService>();
builder.Services.AddScoped<QuotationService>();
builder.Services.AddScoped<ILicenseOfferChecker, LicenseOfferChecker>();
builder.Services.Configure<LicenseOptions>(options =>
{
    options.ProviderWritesEnabled = builder.Configuration.GetValue<bool>("LICENSES_PROVIDER_WRITES_ENABLED");
});
builder.Services.AddScoped<SyncScheduledAutopilotPartnerCenterDevicesJob>();
builder.Services.AddSingleton<InventoryRefresh>();
builder.Services.AddScoped<LicenseSyncJob>();
builder.Services.AddScoped<EndOfTermReadJob>();
builder.Services.AddScoped<FirstCustomerSync>();
builder.Services.AddScoped<IIdentityAccessService, IdentityAccessService>();
builder.Services.AddScoped<CustomerAdminService>();
builder.Services.AddScoped<ICustomerAdminService>(sp => sp.GetRequiredService<CustomerAdminService>());
builder.Services.AddScoped<IAutopilotBatchService, AutopilotBatchService>();
builder.Services.AddScoped<IAutopilotRowValidationService, AutopilotRowValidationService>();
builder.Services.AddScoped<IAutopilotValidationService, AutopilotValidationService>();
builder.Services.AddScoped<IPartnerCenterDeviceGroupCommandService, PartnerCenterDeviceGroupCommandService>();
builder.Services.AddScoped<ValidateAutopilotBatchJob>();
builder.Services.AddScoped<DeviceMoveService>();
builder.Services.AddScoped<DeviceOperationReader>();
builder.Services.AddScoped<DeviceOperationJob>();
builder.Services.AddScoped<RecoverDeviceOperationsJob>();
builder.Services.AddSingleton<DeviceOperationClock>();
builder.Services.AddSingleton(sp => new DeviceOperationQueue(hangfireServerEnabled, id =>
    sp.GetRequiredService<IBackgroundJobClient>().Enqueue<DeviceOperationJob>(job => job.RunAsync(id, CancellationToken.None))));

builder.Services.AddSingleton(sp =>
{
    var credential = new CurrentClientSecretCredential(tenantId, clientId, sp.GetRequiredService<IRuntimeClientSecrets>());
    return new GraphServiceClient(credential, new[] { "https://graph.microsoft.com/.default" });
});

var app = builder.Build();

if (args.Contains("--update-ready", StringComparer.Ordinal))
{
    using var scope = app.Services.CreateScope();
    Environment.ExitCode = UpdateGuard.MspBusy(scope.ServiceProvider) || await UpdateGuard.IsBusyAsync(scope.ServiceProvider.GetRequiredService<PlatformDbContext>(),
        scope.ServiceProvider.GetRequiredService<DeviceOperationReader>(), CancellationToken.None) ? 1 : 0;
    if (Environment.ExitCode == 0 && builder.Configuration["STYRIMP_VERSION"] == "update-trial")
        await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Access.MarkUpdateAsync();
    return;
}

// Check before resolving Hangfire storage, including on trial and staged restore databases.
using (var scope = app.Services.CreateScope())
{
    var check = scope.ServiceProvider.GetService<DatabaseVersionCheck>();
    if (check != null && !await check.CompatibleAsync())
    {
        Console.Error.WriteLine("This database needs a newer version of STYRIMP. Install the version that made the backup or a later release and try again.");
        Environment.ExitCode = 1;
        return;
    }
}

// `dotnet Platform.API.dll --migrate` applies pending EF Core migrations and exits (used by the installer).
if (args.Contains("--migrate", StringComparer.OrdinalIgnoreCase))
{
    using var migrationScope = app.Services.CreateScope();
    var migrationDbContext = migrationScope.ServiceProvider.GetRequiredService<PlatformDbContext>();
    var services = migrationScope.ServiceProvider;
    bool ready;
    try
    {
        ready = await StaffCutover.StartAsync(migrationDbContext, services.GetRequiredService<IAuditService>(),
            services.GetRequiredService<EncryptedClientSecretStore>(), services.GetRequiredService<ClientSecretRotationService>(),
            tenantId, builder.Configuration["PartnerCenter:TenantId"], stagedRestore,
            Environment.GetEnvironmentVariable("STYRIMP_RESTORE_CREDENTIALS") == "1", builder.Configuration["STYRIMP_VERSION"]);
    }
    catch (ClientSecretException)
    {
        Console.Error.WriteLine("Cannot read the MSP app. Restore credentials or use client-secrets.sh clear-app AZURE_AD_CLIENT_SECRET over SSH.");
        Environment.ExitCode = 1;
        return;
    }
    if (!ready)
    {
        Console.Error.WriteLine(StaffCutover.Hold);
        Environment.ExitCode = 1;
        return;
    }
    await migrationDbContext.Access.RunAsync(stagedRestore ? "stage" : "migrate");
    Console.WriteLine("Database migrations applied.");
    return;
}

if (hangfireServerEnabled)
{
    using var scope = app.Services.CreateScope();
    var recurringJobs = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
    BillingSchedule.Register(recurringJobs);
    recurringJobs.AddOrUpdate<WebhookJob>("webhook-deliveries", job => job.RunAsync(CancellationToken.None), Cron.Minutely());
    recurringJobs.AddOrUpdate<LicenseVerificationJob>("license-request-verification",
        job => job.RunAsync(CancellationToken.None), Cron.Hourly(45), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    recurringJobs.AddOrUpdate<LicenseNoticeJob>("license-deadline-notices",
        job => job.RunAsync(CancellationToken.None), Cron.Hourly(50), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    recurringJobs.AddOrUpdate<RenewalReminderJob>("license-renewal-reminders",
        job => job.RunAsync(CancellationToken.None), Cron.Hourly());
    recurringJobs.AddOrUpdate<NotificationJob>("customer-request-notifications",
        job => job.RunAsync(CancellationToken.None), Cron.Minutely());
    recurringJobs.AddOrUpdate<SyncScheduledAutopilotPartnerCenterDevicesJob>(
        "autopilot-partner-center-sync",
        job => job.RunAsync(CancellationToken.None),
        Cron.Hourly(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    recurringJobs.AddOrUpdate<LicenseSyncJob>(LicenseSyncJob.Id,
        job => job.RunAsync(CancellationToken.None), LicenseSyncJob.Schedule,
        new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    recurringJobs.AddOrUpdate<EndOfTermReadJob>(EndOfTermReadJob.Id,
        job => job.RunAsync(CancellationToken.None), EndOfTermReadJob.Schedule,
        new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    recurringJobs.AddOrUpdate<RecoverDeviceOperationsJob>(
        "autopilot-recover-device-operations",
        job => job.RunAsync(CancellationToken.None),
        "*/10 * * * *");
}

// Include binding, authentication and scope failures in the connection's no-store policy.
app.Use(async (context, next) =>
{
    if (context.GetEndpoint()?.Metadata.GetMetadata<FlytimpRoutes.NoStore>() != null)
        context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.Use(async (http, next) =>
{
    if (http.GetEndpoint()?.Metadata.GetMetadata<CustomerAppRequired>() != null && !http.CustomerConfigured())
    {
        http.Response.StatusCode = 404;
        return;
    }
    await next();
});
// Every Partner Center read of a request from a person shares one waiting budget. Jobs and automatic reads never pass here.
app.Use(async (context, next) =>
{
    using var wait = InteractiveWait.Begin();
    await next();
});
app.UseAuthentication();
app.Use(CustomerAuthentication.Guard);
app.UseAuthorization();
app.Use(UpdateGuard.ProtectWrites);
app.Use(async (context, next) =>
{
    var endpoint = context.GetEndpoint();
    if (endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
    {
        await next();
        return;
    }

    if (endpoint?.Metadata.GetMetadata<IAuthorizeData>() is null)
    {
        await next();
        return;
    }

    if (endpoint.Metadata.GetMetadata<SkipResolvedRequestContextMetadata>() is not null)
    {
        await next();
        return;
    }

    if (!(context.User.Identity?.IsAuthenticated ?? false))
    {
        await next();
        return;
    }

    try
    {
        ResolvedRequestContext requestContext;
        if (context.Features.Get<CustomerPerson>() is { } person)
            requestContext = await CustomerAuthentication.ResolveAsync(context, person);
        else
        {
            var input = BuildAuthenticatedUserInput(context);
            if (input is null)
            {
                await WriteJsonAsync(context, StatusCodes.Status401Unauthorized, "You are not signed in.");
                return;
            }

            if (input.TokenRoles.Count == 0)
            {
                await WriteJsonAsync(context, StatusCodes.Status403Forbidden, "No application role is assigned to your account.");
                return;
            }

            var identityAccessService = context.RequestServices.GetRequiredService<IIdentityAccessService>();
            requestContext = await identityAccessService.ResolveRequestContextAsync(input, context.RequestAborted);
        }
        context.SetResolvedRequestContext(requestContext);

        var customerScope = endpoint.Metadata.GetMetadata<RequireCustomerScopeMetadata>();
        // Only the known partner roles reach every customer. Any other role stays inside its own.
        if (customerScope is not null && !HasPartnerRole(requestContext.Roles))
        {
            var routeValue = context.Request.RouteValues[customerScope.RouteValueName]?.ToString();
            if (!Guid.TryParse(routeValue, out var routeCustomerId) || requestContext.CustomerId != routeCustomerId)
            {
                await WriteJsonAsync(context, StatusCodes.Status403Forbidden, "You do not have access to this customer.");
                return;
            }
        }

        var requiredModule = endpoint.Metadata.GetMetadata<RequireModuleMetadata>();
        // A partner device operator works on devices only. Routes stay closed unless they are marked, so a new one starts closed.
        if (requestContext.IsDeviceOperatorOnly && requiredModule is null && endpoint.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>() is null)
        {
            await WriteJsonAsync(context, StatusCodes.Status403Forbidden, "Your role covers devices only. Ask a partner administrator for this area.");
            return;
        }
        if (requiredModule is not null && !requestContext.CanOpen(requiredModule.ModuleId))
        {
            await WriteJsonAsync(context, StatusCodes.Status403Forbidden, requestContext.RoleIncludes(requiredModule.ModuleId)
                ? "This module is not enabled for your customer."
                : "Your role does not include this area.");
            return;
        }
    }
    catch (AccessRejectedException ex)
    {
        await WriteJsonAsync(context, StatusCodes.Status403Forbidden, ex.Message);
        return;
    }

    await next();
});

static string? FirstClaim(ClaimsPrincipal user, params string[] claimTypes)
{
    foreach (var claimType in claimTypes)
    {
        var value = user.FindFirstValue(claimType);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }
    }

    return null;
}

static string[] ReadRoles(ClaimsPrincipal user)
{
    return user.FindAll("roles").Select(c => c.Value)
        .Concat(user.FindAll(ClaimTypes.Role).Select(c => c.Value))
        .Where(value => !value.Equals(CustomerRoles.ChangeRequester, StringComparison.OrdinalIgnoreCase))
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}

static string? TryExtractTenantIdFromIssuer(string? issuer)
{
    if (string.IsNullOrWhiteSpace(issuer))
    {
        return null;
    }

    if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri))
    {
        return null;
    }

    var segments = uri.AbsolutePath.Split("/", StringSplitOptions.RemoveEmptyEntries);
    foreach (var segment in segments)
    {
        if (Guid.TryParse(segment, out _))
        {
            return segment;
        }
    }

    return null;
}

static AuthenticatedUserInput? BuildAuthenticatedUserInput(HttpContext context, bool staffCallback = false)
{
    var user = context.User;
    var objectId = MspAppAuthentication.DirectoryObjectId(user);
    if (objectId == Guid.Empty) return null;
    var oid = objectId.ToString();
    var tenants = user.Claims.Where(c => c.Type is "tid" or "http://schemas.microsoft.com/identity/claims/tenantid").ToArray();
    var loginTid = tenants.Length == 1 ? tenants[0].Value : null;
    var idp = FirstClaim(user, "idp", "http://schemas.microsoft.com/identity/claims/identityprovider");
    var resolvedTenantId = TryExtractTenantIdFromIssuer(idp) ?? loginTid;
    var email = FirstClaim(user, "preferred_username", ClaimTypes.Email, "email", "upn") ?? string.Empty;
    var displayName = FirstClaim(user, "name", ClaimTypes.Name) ?? email ?? oid;
    var roles = ReadRoles(user);

    if (string.IsNullOrWhiteSpace(loginTid) || !Guid.TryParse(resolvedTenantId, out var home))
    {
        return null;
    }

    return new AuthenticatedUserInput
    {
        EntraOid = oid,
        LegacySubject = context.Features.Get<StaffSubject>()?.Value,
        TenantId = home.ToString(),
        LoginTenantId = loginTid,
        FreshStaffSignIn = staffCallback && StaffMembershipProof.FreshToken(user),
        AccountClaims = user.FindAll("acct").Select(c => c.Value).ToArray(),
        IdentityProviders = user.Claims.Where(c => c.Type is "idp" or "http://schemas.microsoft.com/identity/claims/identityprovider")
            .Select(c => c.Value).ToArray(),
        Email = email ?? string.Empty,
        ContactEmail = FirstClaim(user, "email", ClaimTypes.Email),
        DisplayName = displayName ?? email ?? oid,
        TokenRoles = roles
    };
}

static bool HasPartnerRole(IEnumerable<string> roles)
{
    return roles.Any(role => string.Equals(role, "Partner.Admin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "Partner.DeviceOperator", StringComparison.OrdinalIgnoreCase));
}

static bool HasCustomerDeviceWriteRole(IEnumerable<string> roles)
{
    return HasPartnerRole(roles) || CustomerRoles.CanChangeDevices(roles);
}

static AutopilotCapabilitiesResponse CreateAutopilotCapabilitiesResponse(bool deviceChangesEnabled, bool jobsEnabled)
{
    return new AutopilotCapabilitiesResponse
    {
        CanReadDeviceGroups = true,
        CanReadDevices = true,
        CanUploadToExistingDeviceGroup = deviceChangesEnabled,
        CanCreateDeviceGroup = deviceChangesEnabled,
        CanRemoveDevices = deviceChangesEnabled,
        CanMoveDevicesBetweenGroups = deviceChangesEnabled && jobsEnabled,
        CanRenameDeviceGroup = PartnerCenterDeviceGroupCommandService.TransfersEnabled,
        Notes =
        [
            .. deviceChangesEnabled ? Array.Empty<string>() : [DeviceProviderWrites.DisabledMessage],
            "Only the Partner Center-visible subset of Autopilot devices appears here.",
            "Creating a Device Group requires at least one valid device in the request. Empty Device Groups are not supported by Partner Center.",
            .. jobsEnabled ? Array.Empty<string>() : [DeviceMoveService.JobsDisabled],
            "Moving a device removes it and registers it again. Renaming Device Groups is turned off.",
            "Removing the last device can also remove the now-empty Device Group in Partner Center."
        ]
    };
}

static AutopilotDeviceGroupsResponse ToDeviceGroupsResponse(PartnerCenterDeviceBatchesResult result)
{
    return new AutopilotDeviceGroupsResponse
    {
        TotalCount = result.TotalCount,
        Items = result.Items.Select(batch => new AutopilotDeviceGroupResponse
        {
            DeviceGroupId = batch.Id,
            DeviceGroupName = batch.Name ?? batch.Id,
            CreatedAt = batch.CreationDate,
            DeviceCount = batch.DevicesCount,
            Source = "partner_center"
        }).ToArray()
    };
}

static AutopilotDevicesResponse ToDevicesResponse(PartnerCenterDiscoveredDevicesResult result)
{
    return new AutopilotDevicesResponse
    {
        DeviceGroupCount = result.BatchCount,
        TotalCount = result.TotalCount,
        Items = result.Items.Select(device => new AutopilotDeviceResponse
        {
            Id = device.Id,
            SerialNumber = device.SerialNumber,
            ProductKeyPresent = device.ProductKeyPresent,
            HardwareHashPresent = device.HardwareHashPresent,
            Manufacturer = device.OemManufacturerName,
            Model = device.ModelName,
            DeviceGroupId = device.BatchId,
            DeviceGroupName = string.IsNullOrWhiteSpace(device.BatchName) ? device.BatchId : device.BatchName,
            UploadedBy = device.UploadedBy,
            UploadedDate = device.UploadedDate,
            PolicyId = device.PolicyId,
            ProfileId = device.ProfileId,
            Source = "partner_center",
            SnapshotSyncedAt = device.SnapshotSyncedAt
        }).ToArray(),
        NextCursor = result.NextCursor,
        HasMore = result.HasMore,
        Message = result.Message,
        UnavailableDeviceGroups = result.UnavailableDeviceGroups.Select(group => new AutopilotUnavailableDeviceGroupResponse
        {
            DeviceGroupId = group.Id,
            DeviceGroupName = group.Name,
            SnapshotDeviceCount = group.SnapshotDeviceCount,
            SnapshotSyncedAt = group.SnapshotSyncedAt
        }).ToArray()
    };
}

static DeleteAutopilotDevicesResponse ToDeleteDevicesResponse(PartnerCenterDeleteDevicesResult result)
{
    return new DeleteAutopilotDevicesResponse
    {
        OperationId = result.OperationId,
        DeviceGroupId = result.DeviceGroupId,
        DeviceGroupName = result.DeviceGroupName,
        RequestedCount = result.RequestedCount,
        SucceededCount = result.SucceededCount,
        RetryAfterSeconds = result.RetryAfterSeconds,
        FailedCount = result.FailedCount,
        Results = result.Results.Select(item => new DeleteAutopilotDeviceResultResponse
        {
            DeviceId = item.DeviceId,
            Status = item.Status,
            Message = item.Message
        }).ToArray(),
        Notes = result.Notes
    };
}

static AutopilotRenameDeviceGroupPreflightResponse ToRenamePreflightResponse(PartnerCenterDeviceGroupRenamePreflightResult result)
{
    return new AutopilotRenameDeviceGroupPreflightResponse
    {
        SourceDeviceGroupId = result.SourceDeviceGroupId,
        SourceDeviceGroupName = result.SourceDeviceGroupName,
        DeviceCount = result.DeviceCount,
        CanRename = result.CanRename,
        BlockingMessage = result.BlockingMessage
    };
}

static AutopilotDeviceGroupTransitionResponse ToDeviceGroupTransitionResponse(PartnerCenterDeviceGroupTransitionResult result)
{
    return new AutopilotDeviceGroupTransitionResponse
    {
        OperationId = result.OperationId,
        SourceDeviceGroupId = result.SourceDeviceGroupId,
        SourceDeviceGroupName = result.SourceDeviceGroupName,
        TargetDeviceGroupId = result.TargetDeviceGroupId,
        TargetDeviceGroupName = result.TargetDeviceGroupName,
        RequestedCount = result.RequestedCount,
        SucceededCount = result.SucceededCount,
        FailedCount = result.FailedCount,
        SkippedCount = result.SkippedCount,
        SourceDeviceGroupRemoved = result.SourceDeviceGroupRemoved,
        SourceDeviceGroupEmpty = result.SourceDeviceGroupEmpty,
        TargetContainsAllExpectedDevices = result.TargetContainsAllExpectedDevices,
        Results = result.Results.Select(item => new AutopilotDeviceGroupTransitionItemResponse
        {
            DeviceId = item.DeviceId,
            SerialNumber = item.SerialNumber,
            SourceDeviceGroupId = item.SourceDeviceGroupId,
            TargetDeviceGroupId = item.TargetDeviceGroupId,
            Status = item.Status,
            UserErrorReason = item.UserErrorReason
        }).ToArray(),
        Notes = result.Notes
    };
}

static IResult ToTrackedWriteResponse(HttpContext context, PartnerCenterTrackedWriteResult result)
{
    if (!string.IsNullOrWhiteSpace(result.RetryAfter))
    {
        context.Response.Headers.RetryAfter = result.RetryAfter;
    }

    return Results.Json(new AutopilotTrackedWriteResponse
    {
        OperationId = result.OperationId,
        LocalBatchId = result.LocalBatchId,
        DeviceGroupId = result.DeviceGroupId,
        DeviceGroupName = result.DeviceGroupName,
        RequestedCount = result.RequestedCount,
        Status = result.Status,
        ProviderStatusCode = result.ProviderStatusCode,
        StatusUrl = result.StatusUrl,
        RequestId = result.RequestId,
        CorrelationId = result.CorrelationId,
        RetryAfter = result.RetryAfter,
        Message = result.Message
    }, statusCode: string.Equals(result.Status, "accepted", StringComparison.OrdinalIgnoreCase)
        ? StatusCodes.Status202Accepted
        : StatusCodes.Status200OK);
}

static async Task<(AutopilotUploadFile UploadFile, IFormCollection Form)> ReadUploadFormAsync(HttpRequest request, CancellationToken cancellationToken)
{
    if (!request.HasFormContentType)
    {
        throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Content type must be multipart/form-data.");
    }

    var form = await request.ReadFormAsync(cancellationToken);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Please choose a CSV file to upload.");
    }

    var stream = new MemoryStream();
    await file.CopyToAsync(stream, cancellationToken);
    stream.Position = 0;

    return (new AutopilotUploadFile
    {
        FileName = file.FileName,
        Length = file.Length,
        ContentType = file.ContentType,
        Content = stream
    }, form);
}

static string? ReadOptionalFormValue(IFormCollection form, string key)
{
    return form.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value.ToString()
        : null;
}

static IResult JsonMessage(int statusCode, string message)
{
    return Results.Json(new { message }, statusCode: statusCode);
}

static IResult JsonError(int statusCode, string code, string message, object? details = null)
{
    return Results.Json(new
    {
        error = new
        {
            code,
            message,
            details = details ?? Array.Empty<object>()
        }
    }, statusCode: statusCode);
}

static async Task WriteJsonAsync(HttpContext context, int statusCode, string message)
{
    context.Response.StatusCode = statusCode;
    await context.Response.WriteAsJsonAsync(new { message }, cancellationToken: context.RequestAborted);
}

static AuthenticatedUserContext ToActorContext(ResolvedRequestContext requestContext)
{
    return new AuthenticatedUserContext
    {
        UserId = requestContext.UserId,
        EntraOid = requestContext.EntraOid,
        Roles = requestContext.Roles,
        IsPartnerUser = requestContext.IsPartnerUser,
        Customer = requestContext.CustomerId.HasValue
            ? new CustomerSummary
            {
                Id = requestContext.CustomerId.Value,
                TenantId = requestContext.HomeTenantId
            }
            : null
    };
}

var meHandler = async (HttpContext context, PlatformDbContext dbContext, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();

    // The fields always exist, but carry neutral values for a role or module that cannot open them.
    var licenses = requestContext.CanOpen("licenses");
    var requests = licenses || requestContext.CanOpen("azure");
    var customer = requestContext.CustomerId.HasValue
        ? await dbContext.Customers
            .AsNoTracking()
            .Where(item => item.Id == requestContext.CustomerId.Value)
            .Select(item => new
            {
                id = item.Id,
                name = item.Name,
                tenantId = item.TenantId,
                status = item.Status,
                disabledModules = CustomerModuleRoutes.CustomerDisabled(item.AllowedModules, item.DisabledModules, requestContext),
                licensesSyncEnabled = licenses && item.LicensesSyncEnabled,
                licensesLastSyncAttemptAt = licenses ? item.LicensesLastSyncAttemptAt : null,
                licensesLastSyncSuccessAt = licenses ? item.LicensesLastSyncSuccessAt : null,
                licensesLastSyncStatus = licenses ? item.LicensesLastSyncStatus : null,
                licensesLastSyncError = licenses ? item.LicensesLastSyncError : null,
                licensesCommerceMode = requests ? item.LicensesCommerceMode : LicenseRequestPolicy.ViewOnlyMode
            })
            .FirstOrDefaultAsync(cancellationToken)
        : null;

    return Results.Ok(new
    {
        userId = requestContext.UserId,
        customerId = requestContext.CustomerId,
        oid = requestContext.EntraOid,
        homeTenantId = requestContext.HomeTenantId,
        displayName = requestContext.DisplayName,
        email = requestContext.Email,
        roles = requestContext.Roles,
        mayRequestChanges = requestContext.MayRequestChanges,
        staffAppConfirmBy = requestContext.IsPartnerUser ? context.Features.Get<MspActivation>()?.ConfirmBy : null,
        customer
    });
};

var modulesHandler = (HttpContext context) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    var autopilotEnabled = requestContext.CanOpen("autopilot");
    var licensesEnabled = requestContext.CanOpen("licenses");
    var azureEnabled = requestContext.CanOpen("azure");
    var billingEnabled = requestContext.CanOpen("costs");
    var pricesEnabled = requestContext.CanOpen("prices");

    return Results.Ok(new object[]
    {
        new
        {
            key = "autopilot",
            title = "Autopilot",
            description = "Windows Autopilot device enrollment",
            href = "/devices/autopilot",
            enabled = autopilotEnabled,
            comingSoon = false,
            summary = new
            {
                label = "Total devices",
                value = 0
            }
        },
        new
        {
            key = "change-requests",
            title = "Change requests",
            description = "Request changes to users, licenses, shared mailboxes and distribution groups",
            href = "/change-requests",
            enabled = requestContext.CanOpen("change-requests"),
            comingSoon = false
        },
        new
        {
            key = "licenses",
            title = "Licenses",
            description = "Microsoft subscription storefront and request workflow",
            href = "/licenses",
            enabled = licensesEnabled,
            comingSoon = false,
            summary = new
            {
                label = "Tracked subscriptions",
                value = 0
            }
        },
        new
        {
            key = "azure",
            title = "Azure subscriptions",
            description = "View Azure plans and their subscriptions",
            href = "/azure",
            enabled = azureEnabled,
            comingSoon = false,
            summary = new { label = "Azure subscriptions", value = (int?)null }
        },
        new
        {
            key = "costs",
            title = "License billing",
            description = "Price estimates and renewal dates",
            href = "/billing",
            enabled = billingEnabled,
            comingSoon = false,
            summary = new { label = "Subscriptions", value = (int?)null }
        },
        new
        {
            key = "azure-costs",
            title = "Azure billing",
            description = "Azure usage estimates",
            href = "/billing?tab=azure",
            enabled = requestContext.CanOpen("azure-costs"),
            comingSoon = false,
            summary = new { label = "Azure usage", value = (int?)null }
        },
        new
        {
            key = "invoices",
            title = "Invoices",
            description = "Invoices, credit notes and open amounts",
            href = "/billing?tab=customer-invoices",
            enabled = requestContext.CanOpen("invoices"),
            comingSoon = false,
            summary = new { label = "Invoices", value = (int?)null }
        },
        new
        {
            key = "prices",
            title = "Store prices",
            description = "Prices in the license store",
            href = "/licenses",
            enabled = pricesEnabled,
            comingSoon = false,
            summary = new { label = "Prices", value = (int?)null }
        }
    });
};

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/ready", async (PlatformDbContext dbContext, IOptions<FileStorageOptions> storageOptions, CancellationToken cancellationToken) =>
{
    var checks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));

    try
    {
        checks["postgres"] = await dbContext.Database.CanConnectAsync(timeout.Token) ? "ok" : "unavailable";
    }
    catch
    {
        checks["postgres"] = "unavailable";
    }

    try
    {
        var probePath = Path.Combine(storageOptions.Value.RootPath, ".ready-probe");
        Directory.CreateDirectory(storageOptions.Value.RootPath);
        await File.WriteAllTextAsync(probePath, DateTimeOffset.UtcNow.ToString("O"), timeout.Token);
        File.Delete(probePath);
        checks["storage"] = "ok";
    }
    catch
    {
        checks["storage"] = "unavailable";
    }

    var ready = checks.Values.All(static value => string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase));
    var payload = new { status = ready ? "ready" : "not_ready", checks };

    return ready
        ? Results.Ok(payload)
        : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapLicenseRoutes();
app.MapCustomerSignInAdminRoutes(JsonMessage);
app.MapCustomerIdentityRoutes(JsonMessage);
app.MapChangeRequestRoutes(JsonMessage);
app.MapInventoryRoutes(HasPartnerRole);
app.MapFlytimpRoutes(HasPartnerRole, JsonMessage);
app.MapCustomerListRoutes(JsonMessage);
app.MapCustomerTagRoutes(JsonMessage);
app.MapCustomerPickerRoutes(JsonMessage);
app.MapRequestRoutes(HasPartnerRole, JsonMessage);
app.MapAzureRoutes(HasPartnerRole, JsonMessage);
app.MapDeviceOperationRoutes(HasPartnerRole, HasCustomerDeviceWriteRole);
app.MapBillingRoutes();
app.MapQuotationRoutes();
app.MapAzureCostRoutes();
app.MapPartnerInvoiceRoutes();
app.MapAccountingRoutes(JsonError);
app.MapCustomerDiscoveryRoutes(JsonMessage);
app.MapCustomerModuleRoutes(JsonMessage);
app.MapNotificationRoutes();
app.MapWebhookRoutes();
app.MapClientSecretRoutes();
app.MapAppReplacementRoutes((status, code, message) => JsonError(status, code, message));
app.MapActivityRoutes();
app.MapAttentionRoutes();
app.MapSetupRoutes();
app.MapEndServiceRoutes(JsonMessage);
app.MapCustomerReportRoutes(JsonMessage);
app.MapSecurityCheckRoutes();
app.MapConnectionStatusRoutes();
app.MapAccessRecoveryRoutes();
app.MapUpdateRoutes();
app.MapCertificateRoutes();
app.MapIntegrationRoutes();
app.MapGeneralSettingsRoutes();
app.MapBackupRoutes();

app.MapGet("/api/me", meHandler).RequireAuthorization().OpenToCustomers().OpenToDeviceOperators();
app.MapGet("/api/v1/me", meHandler).RequireAuthorization().OpenToCustomers().OpenToDeviceOperators();

var syncLogin = app.MapPost("/api/auth/sync-login", async (HttpContext context, IIdentityAccessService identityAccessService, CancellationToken cancellationToken) =>
{
    // Only the web server's OIDC callback marks this request. The browser proxy never forwards this header.
    var input = BuildAuthenticatedUserInput(context, context.Request.Headers["X-STYRIMP-Staff-Callback"] == "1");
    if (input is null)
    {
        app.Logger.LogWarning("Staff access refused: missing identity");
        return JsonMessage(StatusCodes.Status401Unauthorized, "You are not signed in.");
    }

    if (input.TokenRoles.Count == 0)
    {
        app.Logger.LogWarning("Staff access refused: missing role");
        return JsonMessage(StatusCodes.Status403Forbidden, "No application role is assigned to your account.");
    }

    // Check each original claim before case-insensitive deduplication can hide an unknown role.
    if (context.User.Claims.Any(c => c.Type is "roles" or ClaimTypes.Role &&
        c.Value is not ("Partner.Admin" or "Partner.DeviceOperator") && !CustomerRoles.All.Contains(c.Value, StringComparer.Ordinal)))
    {
        app.Logger.LogWarning("Staff access refused: unknown role");
        return JsonMessage(StatusCodes.Status403Forbidden, "An application role is not recognised. Contact your administrator.");
    }

    try
    {
        var currentUser = await identityAccessService.GetCurrentUserAsync(input, cancellationToken);
        await context.RequestServices.GetRequiredService<StaffMembershipProof>().TryRecordAsync(context.User, currentUser.UserId, cancellationToken, input.FreshStaffSignIn);
        return Results.Ok(new
        {
            userId = currentUser.UserId,
            customerId = currentUser.Customer?.Id,
            oid = currentUser.EntraOid,
            homeTenantId = input.TenantId,
            roles = currentUser.Roles,
            isProvisioned = currentUser.IsProvisioned,
            customerStatus = currentUser.Customer?.Status
        });
    }
    catch (AccessRejectedException ex)
    {
        return JsonMessage(StatusCodes.Status403Forbidden, ex.Message);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonMessage(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Answer(context, ex));
    }
    catch
    {
        return Results.Problem("Could not finish sign-in right now.");
    }
}).RequireAuthorization().SkipResolvedRequestContext();
// Check the scheme already selected. Re-authenticating here could retry a rejected token as staff.
syncLogin.RequireAuthorization(policy => policy.RequireAssertion(auth =>
    auth.Resource is HttpContext http && (!http.CustomerConfigured() ||
        http.Features.Get<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>()
            ?.AuthenticateResult?.Ticket?.AuthenticationScheme == JwtBearerDefaults.AuthenticationScheme)));

app.MapGet("/api/modules", modulesHandler).RequireAuthorization().OpenToCustomers().OpenToDeviceOperators();
app.MapGet("/api/v1/modules", modulesHandler).RequireAuthorization().OpenToCustomers().OpenToDeviceOperators();

app.MapPost("/api/v1/customers/{customerId:guid}/devices/autopilot/batches", async (Guid customerId, HttpContext context, IAutopilotBatchService autopilotBatchService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasCustomerDeviceWriteRole(requestContext.Roles))
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to change devices for this customer.");
    var form = await context.Request.ReadFormAsync(cancellationToken);
    var file = form.Files["file"];
    if (file is null)
    {
        return Results.Json(new { error = new { code = "VALIDATION_FAILED", message = "Please choose a CSV file to upload.", details = Array.Empty<object>() } }, statusCode: StatusCodes.Status400BadRequest);
    }

    await using var uploadStream = file.OpenReadStream();
    var memoryStream = new MemoryStream();
    await uploadStream.CopyToAsync(memoryStream, cancellationToken);
    memoryStream.Position = 0;

    var uploadFile = new AutopilotUploadFile
    {
        FileName = file.FileName,
        ContentType = file.ContentType ?? "text/csv",
        Length = file.Length,
        Content = memoryStream
    };

    try
    {
        var result = await autopilotBatchService.CreateBatchAsync(customerId, uploadFile, ToActorContext(requestContext), cancellationToken);
        return Results.Ok(new AutopilotBatchResponse
        {
            BatchId = result.BatchId,
            Status = result.Status
        });
    }
    catch (AutopilotCsvValidationException ex)
    {
        return Results.Json(new { error = new { code = "VALIDATION_FAILED", message = ex.Message, details = Array.Empty<object>() } }, statusCode: StatusCodes.Status400BadRequest);
    }
    catch
    {
        return Results.Problem("Could not upload the CSV right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/customers/{customerId:guid}/devices/autopilot/batches/{batchId:guid}", async (Guid customerId, Guid batchId, IAutopilotBatchService autopilotBatchService, CancellationToken cancellationToken) =>
{
    try
    {
        var batch = await autopilotBatchService.GetBatchAsync(customerId, batchId, cancellationToken);
        return batch is null
            ? Results.NotFound(new { message = "Batch not found." })
            : Results.Ok(new AutopilotBatchDetailResponse
            {
                BatchId = batch.BatchId,
                CustomerId = batch.CustomerId,
                Filename = batch.Filename,
                Status = batch.Status,
                Total = batch.Total,
                Succeeded = batch.Succeeded,
                Failed = batch.Failed,
                CreatedAt = batch.CreatedAt,
                UpdatedAt = batch.UpdatedAt
            });
    }
    catch
    {
        return Results.Problem("Could not load the batch right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/devices/autopilot/template", () =>
    Results.File(System.Text.Encoding.UTF8.GetBytes(AutopilotCsvTemplate.Content), "text/csv", AutopilotCsvTemplate.FileName))
    .AllowAnonymous().OpenToCustomers();

app.MapGet("/api/v1/customers/{customerId:guid}/ping", (Guid customerId, HttpContext context) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();

    return Results.Ok(new
    {
        routeCustomerId = customerId,
        resolvedUserId = requestContext.UserId,
        resolvedCustomerId = requestContext.CustomerId,
        homeTenantId = requestContext.HomeTenantId,
        roles = requestContext.Roles
    });
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().OpenToDeviceOperators();

app.MapGet("/api/admin/customers", async (HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var customers = await customerAdminService.ListCustomersAsync(cancellationToken);
        return Results.Ok(requestContext.IsDeviceOperatorOnly ? customers.Select(customer => customer.ForDevices()) : customers);
    }
    catch
    {
        return Results.Problem("Could not load customers right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/v1/admin/customers/verify", async (HttpContext context, CreateCustomerRequest request, IPartnerCenterAdapter adapter, CancellationToken token) =>
{
    if (!context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
        return JsonMessage(403, "Only partner administrators can verify customers.");

    context.Response.Headers.CacheControl = "no-store";
    string tenantId;
    try { tenantId = CustomerVerification.NormalizeTenantId(request.TenantId); }
    catch (InvalidOperationException ex) { return JsonMessage(400, ex.Message); }

    PartnerCenterCustomerResult verification;
    try { verification = await adapter.GetCustomerByTenantAsync(tenantId, token); }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex)) { return JsonMessage(429, PartnerCenterBusy.Answer(context, ex)); }
    catch { return JsonMessage(502, "Could not verify the tenant. Try again in a few minutes."); }

    try { CustomerVerification.RequirePartnerCenterId(verification); }
    catch (InvalidOperationException ex) { return JsonMessage(400, ex.Message); }
    catch (CustomerVerificationUnavailableException ex) when (ex.RetryAfter != null) { return JsonMessage(429, PartnerCenterBusy.Answer(context, ex)); }
    catch (CustomerVerificationUnavailableException ex) { return JsonMessage(502, ex.Message); }
    return Results.Ok(new { name = verification.Name });
}).RequireAuthorization();

app.MapPost("/api/admin/customers", async (HttpContext context, CreateCustomerRequest request, CustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.TenantId))
    {
        return JsonMessage(StatusCodes.Status400BadRequest, "Customer name and tenant ID are required.");
    }

    try
    {
        var customer = await customerAdminService.CreateCustomerAsync(request.Name, request.TenantId, null, ToActorContext(requestContext), cancellationToken, request.LicenseBilling, request.AzureBilling);
        // The customer is saved. Nothing about the first read, not even resolving it, may turn the add into an error.
        // Setup shows what happened.
        try { await context.RequestServices.GetRequiredService<FirstCustomerSync>().StartAsync(customer.Id, requestContext.UserId, CancellationToken.None); }
        catch (Exception ex) { context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Setup").LogWarning("The first sync did not start ({Type}).", ex.GetType().Name); }
        return Results.Ok(customer);
    }
    catch (InvalidOperationException ex)
    {
        return JsonMessage(StatusCodes.Status400BadRequest, ex.Message);
    }
    catch (CustomerVerificationUnavailableException ex) when (ex.RetryAfter != null)
    {
        return JsonMessage(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Answer(context, ex));
    }
    catch (CustomerVerificationUnavailableException ex)
    {
        return JsonMessage(StatusCodes.Status502BadGateway, ex.Message);
    }
    catch
    {
        return Results.Problem("Could not create the customer right now.");
    }
}).RequireAuthorization();

app.MapGet("/api/admin/customers/{customerId:guid}", async (Guid customerId, HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!requestContext.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var customer = await customerAdminService.GetCustomerAsync(customerId, cancellationToken);
        return customer is null ? Results.NotFound(new { message = "Customer not found." }) : Results.Ok(customer);
    }
    catch
    {
        return Results.Problem("Could not load customer details right now.");
    }
}).RequireAuthorization();

app.MapPatch("/api/admin/customers/{customerId:guid}/autopilot-partner-center-sync", async (Guid customerId, UpdateAutopilotPartnerCenterSyncRequest request, HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var customer = await customerAdminService.SetAutopilotPartnerCenterSyncEnabledAsync(customerId, request.Enabled, ToActorContext(requestContext), cancellationToken);
        return customer is null ? Results.NotFound(new { message = "Customer not found." }) : Results.Ok(customer);
    }
    catch
    {
        return Results.Problem("Could not update the Partner Center sync setting right now.");
    }
}).RequireAuthorization();

app.MapPatch("/api/admin/customers/{customerId:guid}/modules", async (Guid customerId, UpdateCustomerModulesRequest request, HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var customer = await customerAdminService.UpdateAllowedModulesAsync(customerId, request.AllowedModules, ToActorContext(requestContext), cancellationToken, request.OriginalAllowedModules);
        if (customer is null)
        {
            return Results.NotFound(new { message = "Customer not found." });
        }

        return Results.Ok(customer);
    }
    catch (InvalidOperationException ex)
    {
        return JsonMessage(StatusCodes.Status400BadRequest, ex.Message);
    }
    catch (DbUpdateConcurrencyException)
    {
        return JsonMessage(StatusCodes.Status409Conflict, "Portal access changed. Reload the page and choose again.");
    }
    catch
    {
        return Results.Problem("Could not update customer module access right now.");
    }
}).RequireAuthorization();

app.MapPatch("/api/v1/admin/customers/{customerId:guid}/licenses", async (Guid customerId, UpdateCustomerLicensesSettingsRequest request, HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var customer = await customerAdminService.UpdateLicensesSettingsAsync(customerId, request.SyncEnabled, request.CommerceMode, ToActorContext(requestContext), cancellationToken);
        return customer is null ? Results.NotFound(new { message = "Customer not found." }) : Results.Ok(customer);
    }
    catch (InvalidOperationException ex)
    {
        return JsonMessage(StatusCodes.Status400BadRequest, ex.Message);
    }
    catch
    {
        return Results.Problem("Could not update the license settings right now.");
    }
}).RequireAuthorization();

app.MapPost("/api/v1/admin/customers/{customerId:guid}/licenses/sync/run", async (Guid customerId, HttpContext context, ILicenseCommerceService licenseCommerceService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await licenseCommerceService.SyncSubscriptionsAsync(customerId, ToActorContext(requestContext), cancellationToken);
        return result.Outcome == "disabled"
            ? JsonMessage(403, "This customer is suspended. Check the customer status before syncing licenses.")
            : Results.Ok(result);
    }
    catch (KeyNotFoundException)
    {
        return JsonMessage(404, "Customer not found. Choose another customer.");
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the license sync request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (Exception ex) when (PartnerCenterFailure.Is(ex, cancellationToken))
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Could not sync license data right now.");
    }
    catch
    {
        return Results.Problem("Could not sync license data right now.");
    }
}).RequireAuthorization();

app.MapGet("/api/v1/admin/customers/{customerId:guid}/licenses/subscriptions", async (Guid customerId, HttpContext context, ILicenseCommerceService licenseCommerceService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await licenseCommerceService.ListSubscriptionsAsync(customerId, requestContext.CanOpen("azure"), staff: true, cancellationToken);
        return Results.Ok(result);
    }
    catch
    {
        return Results.Problem("Could not load subscriptions right now.");
    }
}).RequireAuthorization();

app.MapPost("/api/admin/customers/{customerId:guid}/autopilot-partner-center-sync/run", async (Guid customerId, HttpContext context, IAutopilotPartnerCenterSyncService syncService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await syncService.SyncCustomerAsync(customerId, "manual", requestContext.UserId, cancellationToken);
        return result is null ? Results.NotFound(new { message = "Customer not found." }) : Results.Ok(result);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the sync request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Could not sync Partner Center data right now.");
    }
    catch
    {
        return Results.Problem("Could not sync Partner Center data right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/admin/customers/{customerId:guid}/suspend", (Guid customerId, HttpContext context, ICustomerAdminService service, CancellationToken token) =>
    ChangeCustomerAccess(customerId, context, service, false, token)).RequireAuthorization();

app.MapPost("/api/v1/admin/customers/{customerId:guid}/reactivate", (Guid customerId, HttpContext context, ICustomerAdminService service, CancellationToken token) =>
    ChangeCustomerAccess(customerId, context, service, true, token)).RequireAuthorization();

static async Task<IResult> ChangeCustomerAccess(Guid customerId, HttpContext context, ICustomerAdminService service, bool reactivate, CancellationToken token)
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!requestContext.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
        return JsonMessage(403, "Only partner administrators can change customer access.");

    try
    {
        var actor = ToActorContext(requestContext);
        var customer = reactivate ? await service.ReactivateCustomerAsync(customerId, actor, token)
            : await service.SuspendCustomerAsync(customerId, actor, token);
        return customer is null ? JsonMessage(404, "Customer not found.") : Results.Ok(customer);
    }
    catch
    {
        return JsonMessage(500, "Could not confirm customer access. Reload the customer before trying again.");
    }
}

app.MapPost("/api/admin/customers/{customerId:guid}/users/{userId:guid}/role", async (Guid customerId, Guid userId, ChangeCustomerRoleRequest request, HttpContext context, ICustomerAdminService customerAdminService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    if (string.IsNullOrWhiteSpace(request.Role))
    {
        return JsonMessage(StatusCodes.Status400BadRequest, "Role is required.");
    }

    try
    {
        var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
        var identity = await db.CustomerIdentities.AsNoTracking().SingleOrDefaultAsync(i => i.CustomerId == customerId &&
            i.UserId == userId && (i.GuestKey == null || i.GuestBlocked), cancellationToken);
        if (identity != null)
        {
            if (!requestContext.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return JsonMessage(403, "Customer access cannot be changed. Contact your administrator.");
            if (!IdentityStates.IsAssignable(request.Role))
                return JsonMessage(400, "Choose a customer role.");
            if (!await context.Identities().ChangeAsync(customerId, identity.Id, requestContext.UserId, IdentityState.Approved,
                IdentityChange.ChangeRole, request.Role, token: cancellationToken))
                return JsonMessage(409, "Reload the user and check their sign-in status.");
            var detail = await customerAdminService.GetCustomerAsync(customerId, cancellationToken);
            return Results.Ok(detail!.Users.Single(u => u.UserId == userId));
        }
        return await db.Users.AnyAsync(u => u.Id == userId && u.CustomerId == customerId, cancellationToken)
            ? JsonMessage(409, "Former guest accounts have no access. Approve an organisation sign-in request to assign a role.")
            : Results.NotFound(new { message = "Customer user not found." });
    }
    catch (InvalidOperationException ex)
    {
        return JsonMessage(StatusCodes.Status400BadRequest, ex.Message);
    }
    catch
    {
        return Results.Problem("Could not update the user role right now.");
    }
}).RequireAuthorization();

app.MapGet("/api/v1/customers/{customerId:guid}/devices/autopilot/capabilities", (Guid customerId, HttpContext context, IConfiguration configuration) =>
{
    _ = customerId;
    _ = context.GetRequiredResolvedRequestContext();
    return Results.Ok(CreateAutopilotCapabilitiesResponse(DeviceProviderWrites.AreEnabled(configuration), context.RequestServices.GetRequiredService<DeviceOperationQueue>().Enabled));
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/capabilities", (Guid customerId, HttpContext context, IConfiguration configuration) =>
{
    _ = customerId;
    var requestContext = context.GetRequiredResolvedRequestContext();
    return !HasPartnerRole(requestContext.Roles)
        ? JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.")
        : Results.Ok(CreateAutopilotCapabilitiesResponse(DeviceProviderWrites.AreEnabled(configuration), context.RequestServices.GetRequiredService<DeviceOperationQueue>().Enabled));
}).RequireAuthorization().OpenToDeviceOperators();

app.MapGet("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename-preflight", async (Guid customerId, string sourceDeviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    _ = context.GetRequiredResolvedRequestContext();

    try
    {
        var result = await commandService.GetRenamePreflightAsync(customerId, sourceDeviceGroupId, cancellationToken);
        return Results.Ok(ToRenamePreflightResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (ex.StatusCode == StatusCodes.Status429TooManyRequests) context.Response.Headers.RetryAfter = RetryAdvice.Seconds(ex.RetryAfter);
        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Could not load rename readiness right now.");
    }
    catch
    {
        return Results.Problem("Could not load rename readiness right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename-preflight", async (Guid customerId, string sourceDeviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await commandService.GetRenamePreflightAsync(customerId, sourceDeviceGroupId, cancellationToken);
        return Results.Ok(ToRenamePreflightResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (ex.StatusCode == StatusCodes.Status429TooManyRequests) context.Response.Headers.RetryAfter = RetryAdvice.Seconds(ex.RetryAfter);
        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Could not load rename readiness right now.");
    }
    catch
    {
        return Results.Problem("Could not load rename readiness right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapGet("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups", async (Guid customerId, HttpContext context, IPartnerCenterDeviceDiscoveryService deviceDiscoveryService, CancellationToken cancellationToken) =>
{
    _ = context.GetRequiredResolvedRequestContext();

    try
    {
        var result = await deviceDiscoveryService.GetDeviceBatchesAsync(customerId, cancellationToken);
        return result is null
            ? Results.NotFound(new { message = "Customer not found." })
            : Results.Ok(ToDeviceGroupsResponse(result));
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Partner Center did not return the Device Groups. Try again in a few minutes.");
    }
    catch
    {
        return Results.Problem("Could not load Device Groups right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups", async (Guid customerId, HttpContext context, IPartnerCenterDeviceDiscoveryService deviceDiscoveryService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await deviceDiscoveryService.GetDeviceBatchesAsync(customerId, cancellationToken);
        return result is null
            ? Results.NotFound(new { message = "Customer not found." })
            : Results.Ok(ToDeviceGroupsResponse(result));
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Partner Center did not return the Device Groups. Try again in a few minutes.");
    }
    catch
    {
        return Results.Problem("Could not load Device Groups right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapGet("/api/v1/customers/{customerId:guid}/devices/autopilot/devices", async (Guid customerId, int? limit, string? cursor, HttpContext context, IPartnerCenterDeviceDiscoveryService deviceDiscoveryService, CancellationToken cancellationToken) =>
{
    _ = context.GetRequiredResolvedRequestContext();

    try
    {
        var result = await deviceDiscoveryService.GetDevicesAsync(customerId, limit ?? 50, cursor, cancellationToken);
        return result is null
            ? Results.NotFound(new { message = "Customer not found." })
            : Results.Ok(ToDevicesResponse(result));
    }
    catch (DeviceListExpiredException ex)
    {
        return JsonError(StatusCodes.Status409Conflict, "DEVICE_LIST_EXPIRED", ex.Message);
    }
    catch (ArgumentException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Partner Center did not return the Device Groups for this customer. Try again in a few minutes.");
    }
    catch
    {
        return Results.Problem("Could not load devices right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapGet("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/devices", async (Guid customerId, int? limit, string? cursor, HttpContext context, IPartnerCenterDeviceDiscoveryService deviceDiscoveryService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var result = await deviceDiscoveryService.GetDevicesAsync(customerId, limit ?? 50, cursor, cancellationToken);
        return result is null
            ? Results.NotFound(new { message = "Customer not found." })
            : Results.Ok(ToDevicesResponse(result));
    }
    catch (DeviceListExpiredException ex)
    {
        return JsonError(StatusCodes.Status409Conflict, "DEVICE_LIST_EXPIRED", ex.Message);
    }
    catch (ArgumentException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (Exception ex) when (PartnerCenterBusy.Is(ex))
    {
        return JsonError(StatusCodes.Status429TooManyRequests, PartnerCenterBusy.Code, PartnerCenterBusy.Answer(context, ex));
    }
    catch (PartnerCenterAuthorizationException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_AUTHORIZATION_FAILED", "Partner Center rejected the request. Check the permissions for STYRIMP - Partner Center.");
    }
    catch (PartnerCenterApiException)
    {
        return JsonError(StatusCodes.Status502BadGateway, "PARTNER_CENTER_REQUEST_FAILED", "Partner Center did not return the Device Groups for this customer. Try again in a few minutes.");
    }
    catch
    {
        return Results.Problem("Could not load devices right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload", async (Guid customerId, string deviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasCustomerDeviceWriteRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        var (uploadFile, _) = await ReadUploadFormAsync(context.Request, cancellationToken);
        var result = await commandService.UploadDevicesAsync(customerId, deviceGroupId, uploadFile, ToActorContext(requestContext), cancellationToken);
        return ToTrackedWriteResponse(context, result);
    }
    catch (AutopilotCsvValidationException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not upload devices right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapPost("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload", async (Guid customerId, string deviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        var (uploadFile, _) = await ReadUploadFormAsync(context.Request, cancellationToken);
        var result = await commandService.UploadDevicesAsync(customerId, deviceGroupId, uploadFile, ToActorContext(requestContext), cancellationToken);
        return ToTrackedWriteResponse(context, result);
    }
    catch (AutopilotCsvValidationException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not upload devices right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups", async (Guid customerId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasCustomerDeviceWriteRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        PartnerCenterTrackedWriteResult result;
        if (context.Request.HasFormContentType)
        {
            var (uploadFile, form) = await ReadUploadFormAsync(context.Request, cancellationToken);
            result = await commandService.CreateDeviceGroupFromCsvAsync(
                customerId,
                ReadOptionalFormValue(form, "deviceGroupId"),
                ReadOptionalFormValue(form, "deviceGroupName"),
                uploadFile,
                ToActorContext(requestContext),
                cancellationToken);
        }
        else
        {
            var request = await context.Request.ReadFromJsonAsync<CreateAutopilotDeviceGroupRequest>(cancellationToken: cancellationToken)
                ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");

            result = await commandService.CreateDeviceGroupFromJsonAsync(
                customerId,
                request.DeviceGroupId,
                request.DeviceGroupName,
                request.Devices.Select(device => new PartnerCenterDeviceRegistrationInput
                {
                    SerialNumber = device.SerialNumber,
                    WindowsProductId = device.WindowsProductId,
                    HardwareHash = device.HardwareHash,
                    Manufacturer = device.Manufacturer,
                    Model = device.Model
                }).ToArray(),
                ToActorContext(requestContext),
                cancellationToken);
        }

        return ToTrackedWriteResponse(context, result);
    }
    catch (AutopilotCsvValidationException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not create the Device Group right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapPost("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups", async (Guid customerId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        PartnerCenterTrackedWriteResult result;
        if (context.Request.HasFormContentType)
        {
            var (uploadFile, form) = await ReadUploadFormAsync(context.Request, cancellationToken);
            result = await commandService.CreateDeviceGroupFromCsvAsync(
                customerId,
                ReadOptionalFormValue(form, "deviceGroupId"),
                ReadOptionalFormValue(form, "deviceGroupName"),
                uploadFile,
                ToActorContext(requestContext),
                cancellationToken);
        }
        else
        {
            var request = await context.Request.ReadFromJsonAsync<CreateAutopilotDeviceGroupRequest>(cancellationToken: cancellationToken)
                ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");

            result = await commandService.CreateDeviceGroupFromJsonAsync(
                customerId,
                request.DeviceGroupId,
                request.DeviceGroupName,
                request.Devices.Select(device => new PartnerCenterDeviceRegistrationInput
                {
                    SerialNumber = device.SerialNumber,
                    WindowsProductId = device.WindowsProductId,
                    HardwareHash = device.HardwareHash,
                    Manufacturer = device.Manufacturer,
                    Model = device.Model
                }).ToArray(),
                ToActorContext(requestContext),
                cancellationToken);
        }

        return ToTrackedWriteResponse(context, result);
    }
    catch (AutopilotCsvValidationException ex)
    {
        return JsonError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message);
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not create the Device Group right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapDelete("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices", async (Guid customerId, string deviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasCustomerDeviceWriteRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteAutopilotDevicesRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.RemoveDevicesAsync(customerId, deviceGroupId, request.DeviceIds, ToActorContext(requestContext), cancellationToken);
        return Results.Ok(ToDeleteDevicesResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not remove devices right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapDelete("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices", async (Guid customerId, string deviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, IConfiguration configuration, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    // Refused before the body is read, so nothing is parsed or buffered.
    if (!DeviceProviderWrites.AreEnabled(configuration))
    {
        return JsonError(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteAutopilotDevicesRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.RemoveDevicesAsync(customerId, deviceGroupId, request.DeviceIds, ToActorContext(requestContext), cancellationToken);
        return Results.Ok(ToDeleteDevicesResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not remove devices right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/v1/customers/{customerId:guid}/devices/autopilot/devices/move", async (Guid customerId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!CustomerRoles.CanChangeDevices(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<MoveAutopilotDevicesRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.MoveDevicesAsync(
            customerId,
            request.SourceDeviceGroupId ?? string.Empty,
            request.TargetDeviceGroupId ?? string.Empty,
            request.DeviceIds,
            ToActorContext(requestContext),
            cancellationToken);
        return Results.Ok(ToDeviceGroupTransitionResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not move devices right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapPost("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/devices/move", async (Guid customerId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<MoveAutopilotDevicesRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.MoveDevicesAsync(
            customerId,
            request.SourceDeviceGroupId ?? string.Empty,
            request.TargetDeviceGroupId ?? string.Empty,
            request.DeviceIds,
            ToActorContext(requestContext),
            cancellationToken);
        return Results.Ok(ToDeviceGroupTransitionResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not move devices right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.MapPost("/api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename", async (Guid customerId, string sourceDeviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!CustomerRoles.CanChangeDevices(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have permission to manage Autopilot devices. Ask your administrator for a role that can change devices.");
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<RenameAutopilotDeviceGroupRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.RenameDeviceGroupAsync(
            customerId,
            sourceDeviceGroupId,
            request.NewDeviceGroupId ?? string.Empty,
            ToActorContext(requestContext),
            cancellationToken);
        return Results.Ok(ToDeviceGroupTransitionResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not rename the Device Group right now.");
    }
}).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");

app.MapPost("/api/v1/admin/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename", async (Guid customerId, string sourceDeviceGroupId, HttpContext context, IPartnerCenterDeviceGroupCommandService commandService, CancellationToken cancellationToken) =>
{
    var requestContext = context.GetRequiredResolvedRequestContext();
    if (!HasPartnerRole(requestContext.Roles))
    {
        return JsonMessage(StatusCodes.Status403Forbidden, "You do not have access to the partner console.");
    }

    try
    {
        var request = await context.Request.ReadFromJsonAsync<RenameAutopilotDeviceGroupRequest>(cancellationToken: cancellationToken)
            ?? throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Request body is required.");
        var result = await commandService.RenameDeviceGroupAsync(
            customerId,
            sourceDeviceGroupId,
            request.NewDeviceGroupId ?? string.Empty,
            ToActorContext(requestContext),
            cancellationToken);
        return Results.Ok(ToDeviceGroupTransitionResponse(result));
    }
    catch (PartnerCenterDeviceGroupOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.RetryAfter))
        {
            context.Response.Headers.RetryAfter = ex.RetryAfter;
        }

        return JsonError(ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
    }
    catch
    {
        return Results.Problem("Could not rename the Device Group right now.");
    }
}).RequireAuthorization().OpenToDeviceOperators();

app.Run();

sealed record RequireCustomerScopeMetadata(string RouteValueName = "customerId");
sealed record RequireModuleMetadata(string ModuleId);
sealed class SkipResolvedRequestContextMetadata;
sealed class OpenToDeviceOperatorsMetadata;

static class EndpointConventionBuilderExtensions
{
    public static TBuilder RequireCustomerScope<TBuilder>(this TBuilder builder, string routeValueName = "customerId")
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new RequireCustomerScopeMetadata(routeValueName));
        return builder;
    }

    public static TBuilder RequireModule<TBuilder>(this TBuilder builder, string moduleId)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new RequireModuleMetadata(moduleId));
        return builder;
    }

    /// <summary>Lets partner device operators in. The route must show devices only, or limit its own content.</summary>
    public static TBuilder OpenToDeviceOperators<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new OpenToDeviceOperatorsMetadata());
        return builder;
    }

    public static TBuilder SkipResolvedRequestContext<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new SkipResolvedRequestContextMetadata());
        return builder;
    }
}

static class HttpContextResolvedRequestContextExtensions
{
    private const string ItemKey = "__resolved_request_context";

    public static void SetResolvedRequestContext(this HttpContext context, ResolvedRequestContext requestContext)
    {
        context.Items[ItemKey] = requestContext;
    }

    public static ResolvedRequestContext GetRequiredResolvedRequestContext(this HttpContext context)
    {
        if (context.Items.TryGetValue(ItemKey, out var value) && value is ResolvedRequestContext requestContext)
        {
            return requestContext;
        }

        throw new InvalidOperationException("Resolved request context is not available.");
    }
}
