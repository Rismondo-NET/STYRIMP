using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.Tests;

/// <summary>
/// Runs the real API pipeline and migrations against a new, empty PostgreSQL database that is dropped afterwards.
/// Set STYRIMP_TEST_POSTGRES to a server connection string whose user may create databases; without it the tests are skipped.
/// Sign-in is replaced by request headers and Partner Center by <see cref="FakePartnerCenter"/>: nothing leaves the machine.
/// </summary>
public sealed class DatabaseFactory : IAsyncLifetime
{
    public const string Partner = "00000000-0000-0000-0000-000000000001";
    public const string VariableName = "STYRIMP_TEST_POSTGRES";
    private static readonly string? Server = Environment.GetEnvironmentVariable(VariableName);

    private readonly string _databaseName = $"styrimp_test_{Guid.NewGuid():N}";
    public string AccessDirectory => Path.Combine(Path.GetTempPath(), _databaseName);
    private ApiFactory? _baseFactory;
    private WebApplicationFactory<Program>? _factory;

    public FakePartnerCenter PartnerCenter { get; } = DispatchProxy.Create<IPartnerCenterAdapter, FakePartnerCenter>() as FakePartnerCenter
        ?? throw new InvalidOperationException("The Partner Center test double could not be created.");

    /// <summary>Everything the API has logged, with exceptions.</summary>
    public ConcurrentQueue<string> Logs { get; } = [];

    public WebApplicationFactory<Program> Factory
    {
        get
        {
            Assert.SkipWhen(_factory is null, $"{VariableName} is not set.");
            return _factory!;
        }
    }

    public ValueTask InitializeAsync() => InitializeAsync(migrate: true);

    internal async ValueTask InitializeAsync(bool migrate)
    {
        if (string.IsNullOrWhiteSpace(Server))
        {
            return;
        }

        await ExecuteOnServerAsync($"CREATE DATABASE {_databaseName}");
        var connectionString = new NpgsqlConnectionStringBuilder(Server) { Database = _databaseName, Pooling = false }.ConnectionString;

        _baseFactory = new ApiFactory();
        _factory = _baseFactory.WithWebHostBuilder(builder => builder.UseSetting("PartnerCenter:TenantId", Partner).ConfigureTestServices(services =>
        {
            services.AddSingleton(new AccessRecordStore(AccessDirectory));
            services.RemoveAll<DbContextOptions<PlatformDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<PlatformDbContext>>();
            services.AddDbContext<PlatformDbContext>(options => options.UseNpgsql(connectionString));
            services.AddSingleton<ILoggerProvider>(new QueueLoggerProvider(Logs));
            // It records backups on its own every 15 seconds, so slow runs saw audit events no test had caused.
            services.Remove(services.Single(s => s.ImplementationType == typeof(Platform.API.Services.SettingsObserver)));
            services.RemoveAll<IPartnerCenterAdapter>();
            services.AddSingleton((IPartnerCenterAdapter)(object)PartnerCenter);
            services.AddAuthentication(HeaderAuthentication.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>(HeaderAuthentication.SchemeName, null);
            services.Configure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = HeaderAuthentication.SchemeName;
                options.DefaultChallengeScheme = HeaderAuthentication.SchemeName;
            });
        }));

        if (!migrate) return;
        await UseDatabaseAsync(async database =>
        {
            await database.Database.MigrateAsync();
            await database.Access.RunAsync("migrate");
            await database.AuditEvents.Where(e => e.Action == "access.initialized").ExecuteDeleteAsync();
            return true;
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is null)
        {
            return;
        }

        await _factory.DisposeAsync();
        if (Directory.Exists(AccessDirectory)) Directory.Delete(AccessDirectory, true);
        await _baseFactory!.DisposeAsync();
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE)");
    }

    public async Task<T> UseDatabaseAsync<T>(Func<PlatformDbContext, Task<T>> action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
    }

    /// <summary>Makes PostgreSQL refuse every audit event of one customer.</summary>
    public Task<int> RejectAuditEventsAsync(Guid customerId) => UseDatabaseAsync(database => database.Database.ExecuteSqlRawAsync($"ALTER TABLE audit_events ADD CONSTRAINT \"reject_{customerId:N}\" CHECK (customer_id <> '{customerId:D}') NOT VALID"));

    /// <summary>Adds a customer with one user and returns a client that is signed in as that user.</summary>
    public Task<SignedInCustomer> AddCustomerAsync(string role = "Customer.Admin", Action<Customer>? configure = null) =>
        CreateCustomerAsync(role, configure, portal: true);

    public Task<SignedInCustomer> AddLegacyCustomerAsync(string role = "Customer.Admin", Action<Customer>? configure = null) =>
        CreateCustomerAsync(role, configure, portal: false);

    private async Task<SignedInCustomer> CreateCustomerAsync(string role, Action<Customer>? configure, bool portal)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Name = "Test customer",
            PortalSignInEnabled = portal,
            TenantId = Guid.NewGuid().ToString("D"),
            PartnerCenterId = Guid.NewGuid().ToString("D"),
            AllowedModules = ["autopilot", "licenses"],
            PcLastVerifiedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        configure?.Invoke(customer);
        return new SignedInCustomer(customer, await AddUserAsync(customer.TenantId, role, customer, portal));
    }

    public Task<HttpClient> AddPartnerAsync(string role = "Partner.Admin") => AddUserAsync(Partner, role, customer: null);

    public Task<HttpClient> AddPortalUserAsync(Customer customer, string role) =>
        AddUserAsync(customer.TenantId, role, customer, portal: true, existing: true);

    private async Task<HttpClient> AddUserAsync(string tenantId, string role, Customer? customer, bool portal = false, bool existing = false)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            EntraOid = Guid.NewGuid().ToString("D"),
            HomeTenantId = tenantId,
            CustomerId = customer?.Id,
            DisplayName = "Test user",
            Email = "user@example.test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await UseDatabaseAsync(async database =>
        {
            if (customer is not null && !existing)
            {
                database.Customers.Add(customer);
                await database.SaveChangesAsync();
            }

            database.Users.Add(user);
            if (portal && Guid.TryParse(tenantId, out var tenant) && IdentityStates.IsAssignable(role))
            {
                user.HomeTenantId = tenant.ToString();
                database.CustomerIdentities.Add(new CustomerIdentity
                {
                    Id = Guid.NewGuid(), CustomerId = customer!.Id, UserId = user.Id, TenantId = tenant,
                    ObjectId = Guid.Parse(user.EntraOid), Status = IdentityState.Approved, Role = role
                });
            }
            return await database.SaveChangesAsync();
        });

        return CreateClient(user.EntraOid, user.HomeTenantId, portal && IdentityStates.IsAssignable(role) ? "portal" : role);
    }

    /// <summary>Returns a client that is signed in as this person. Nothing is stored.</summary>
    public HttpClient CreateClient(string oid, string tenantId, string role)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(HeaderAuthentication.SchemeName, $"{oid};{tenantId};{role}");
        return client;
    }

    private static async Task ExecuteOnServerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

internal sealed class QueueLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue($"{formatter(state, exception)} {exception}");
    public void Dispose() { }
}

public sealed record SignedInCustomer(Customer Customer, HttpClient Client);

/// <summary>Reads "oid;tid;role" from the Authorization header. Exists only in the test host.</summary>
public sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestHeader";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header)
            || header.Scheme != SchemeName
            || header.Parameter?.Split(';') is not [var oid, var tid, var role])
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (role == "portal" && Guid.TryParse(tid, out var tenant))
            Context.Features.Set(new CustomerPerson(tenant, Guid.Parse(oid), null, null));
        var identity = new ClaimsIdentity([new Claim("acct", "0"), new Claim("oid", oid), new Claim("tid", tid), ..role.Split('+').Select(item => new Claim("roles", item))], SchemeName);
        foreach (var (key, claim) in new[] { ("Test-Login", "preferred_username"), ("Test-Email", "email"), ("Test-Mapped-Email", ClaimTypes.Email) })
            if (Request.Headers.TryGetValue(key, out var value)) identity.AddClaim(new Claim(claim, value.ToString()));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>Answers tenant lookups and records every other call, so a test can show that nothing was written.</summary>
public class FakePartnerCenter : DispatchProxy
{
    public Func<CancellationToken, Task<IReadOnlyCollection<PartnerCenterCustomer>>>? Customers { get; set; }
    public Dictionary<string, PartnerCenterCustomerResult> Tenants { get; } = [];
    /// <summary>By Partner Center customer ID. A customer without an entry gets a provider failure.</summary>
    public Dictionary<string, IReadOnlyCollection<PartnerCenterSubscriptionResult>> Subscriptions { get; } = [];
    public Dictionary<string, Func<Task<IReadOnlyCollection<PartnerCenterSubscriptionResult>>>> OnSubscriptions { get; } = [];
    public Dictionary<(string Customer, Guid Subscription), Func<SubscriptionDetails>> SubscriptionDetailsById { get; } = [];
    public Dictionary<(string Customer, Guid Subscription), Func<RefundableQuantity?>> SeatReports { get; } = [];
    public Dictionary<(string Customer, Guid Plan), Func<IReadOnlyCollection<PartnerCenterAzureEntitlement>>> AzureEntitlements { get; } = [];
    public Dictionary<string, PartnerCenterDeviceBatchResult> Batches { get; } = [];
    public Dictionary<string, IReadOnlyCollection<PartnerCenterBatchDeviceResult>> Devices { get; } = [];
    public Dictionary<string, Func<Task>> OnDeviceBatches { get; } = [];
    public List<(string Method, string? CustomerId)> Calls { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        lock (Calls) Calls.Add((targetMethod!.Name, args?[0] as string));
        return targetMethod.Name switch
        {
            nameof(IPartnerCenterAdapter.GetCustomersAsync) => Customers!((CancellationToken)args![0]!),
            nameof(IPartnerCenterAdapter.GetCustomerByTenantAsync) => Task.FromResult(Tenants.GetValueOrDefault((string)args![0]!) ?? new PartnerCenterCustomerResult()),
            nameof(IPartnerCenterAdapter.GetSubscriptionDetailsAsync) => Task.FromResult(
                SubscriptionDetailsById.TryGetValue(((string)args![0]!, (Guid)args[1]!), out var read) ? read()
                    : new SubscriptionDetails(SeatReports[((string)args[0]!, (Guid)args[1]!)](), EndOfTerm.Unknown)),
            nameof(IPartnerCenterAdapter.GetAzureEntitlementsAsync) => Task.FromResult(AzureEntitlements[((string)args![0]!, (Guid)args[1]!)]()),
            nameof(IPartnerCenterAdapter.GetDeviceBatchesAsync) => GetDeviceBatchesAsync((string)args![0]!),
            nameof(IPartnerCenterAdapter.GetBatchDevicesAsync) => Task.FromResult(Devices.GetValueOrDefault((string)args![0]!) ?? [new() { Id = "device", HardwareHash = "hash" }]),
            nameof(IPartnerCenterAdapter.GetSubscriptionsAsync) when OnSubscriptions.Remove((string)args![0]!, out var action) => action(),
            nameof(IPartnerCenterAdapter.GetSubscriptionsAsync) => Subscriptions.TryGetValue((string)args![0]!, out var subscriptions)
                ? Task.FromResult(subscriptions)
                : Task.FromException<IReadOnlyCollection<PartnerCenterSubscriptionResult>>(new PartnerCenterApiException("Partner Center request failed.", "raw provider text")),
            _ => throw new NotSupportedException($"Unexpected Partner Center call: {targetMethod.Name}")
        };
    }

    private async Task<IReadOnlyCollection<PartnerCenterDeviceBatchResult>> GetDeviceBatchesAsync(string customerId)
    {
        if (OnDeviceBatches.TryGetValue(customerId, out var action))
        {
            await action();
        }

        return Batches.TryGetValue(customerId, out var batch) ? [batch] : [];
    }
}
