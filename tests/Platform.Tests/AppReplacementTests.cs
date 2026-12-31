using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

[Collection("Credential CLI console")]
public sealed class AppReplacementTests(DatabaseFactory db) : IClassFixture<DatabaseFactory>
{
    private const string Partner = ClientSecretKeys.PartnerCenter;
    private const string Customer = ClientSecretKeys.Customer;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid actor = Guid.NewGuid();

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Forms = [];
        public string? Refused;
        public int Reads;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                var form = await request.Content!.ReadAsStringAsync(token);
                Forms.Add(form);
                if (Refused != null && form.Contains(Refused))
                    return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error_codes = new[] { 700016 }, error_description = "synthetic-provider-private" }) };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "synthetic-bearer-" + Forms.Count, expires_in = 3600 }) };
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.partnercenter.microsoft.com/v1/customers", request.RequestUri.GetLeftPart(UriPartial.Path));
            if (request.RequestUri.Query == "?size=1") Reads++;
            else Assert.Equal("?size=500", request.RequestUri.Query);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[]}""") };
        }
    }

    private static RotationFixture Fixture()
    {
        var f = new RotationFixture();
        f.Configuration["AzureAd:TenantId"] = f.Configuration["PartnerCenter:TenantId"] = DatabaseFactory.Partner;
        f.Configuration["AzureAd:ClientId"] = Guid.NewGuid().ToString();
        f.Configuration["PartnerCenter:ClientId"] = Guid.NewGuid().ToString();
        f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = Guid.NewGuid().ToString();
        f.Configuration[Customer] = "synthetic-portal";
        return f;
    }

    internal static async Task SwitchCustomerAsync(DatabaseFactory db, RotationFixture f, Guid next)
    {
        using var transport = new Transport();
        f.Configuration["AzureAd:TenantId"] = Guid.NewGuid().ToString();
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, db.Factory.Services));
            var actor = Guid.NewGuid();
            var prepared = await service.ChangeAppAsync(Customer, "prepare", f.Revision(true), actor, Token,
                next, "synthetic-new", DateTimeOffset.UtcNow.AddDays(20));
            Assert.NotNull(prepared.Impact?.Approved);
            return await service.ChangeAppAsync(Customer, "switch", prepared.Metadata.Credentials[2].Revision!.Value, actor, Token);
        });
    }

    [Fact]
    public async Task Partner_pair_and_both_caches_follow_switch_and_back_without_touching_original_files()
    {
        using var f = Fixture();
        using var transport = new Transport();
        using var cache = new PartnerCenterTokenCache();
        using var graphCache = new PartnerCenterTokenCache();
        using var http = transport.CreateClient("graph");
        var graph = new IntegrationGraphToken(http, f.Configuration, f.Store, graphCache);
        var other = new EncryptedClientSecretStore(f.Configuration);
        using var adapter = new PartnerCenterAdapter(transport, f.Configuration, NullLogger<PartnerCenterAdapter>.Instance,
            other, cache);
        using var services = new ServiceCollection().AddSingleton<IPartnerCenterAdapter>(adapter).BuildServiceProvider();
        await f.ReplaceAsync(Partner, "synthetic-original");
        var original = File.ReadAllBytes(Path.Combine(f.Root, EncryptedClientSecretStore.FileName));
        var oldId = f.Configuration["PartnerCenter:ClientId"]!;
        var next = Guid.NewGuid();
        async Task Read(string id, string value)
        {
            var count = transport.Forms.Count;
            for (var n = 0; n < 2; n++)
            {
                await adapter.GetCustomersAsync(Token);
                await graph.Bearer(() => Task.CompletedTask, TimeSpan.FromSeconds(5), Token);
            }
            Assert.Equal(count + 2, transport.Forms.Count);
            Assert.All(transport.Forms.Skip(count), form =>
            {
                Assert.Contains("client_id=" + id, form);
                Assert.Contains("client_secret=" + value, form);
            });
        }
        await db.UseDatabaseAsync(async database =>
        {
            await database.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true), Token);
            var service = new ClientSecretRotationService(f.Store, new ClientSecretValidator(transport, f.Configuration),
                f.Audit, new AppReplacementChecks(database, transport, f.Configuration, services));
            var initial = f.Revision();
            var prepared = await service.ChangeAppAsync(Partner, "prepare", initial, actor, Token, next,
                "synthetic-candidate", DateTimeOffset.UtcNow.AddDays(45));
            Assert.True(prepared.Impact!.Invoices);
            Assert.False(other.HasActiveReplacement(Partner));
            Assert.Equal(2, transport.Forms.Count);
            Assert.Equal(1, transport.Reads);
            await Read(oldId, "synthetic-original");
            var revision = prepared.Metadata.Credentials[1].Revision!.Value;
            Assert.Equal(409, (await Assert.ThrowsAsync<ClientSecretException>(() =>
                service.ChangeAppAsync(Partner, "switch", initial, actor, Token))).StatusCode);
            using var waiting = new PartnerCenterTokenCache();
            var active = prepared.Metadata.Credentials[1];
            var bearer = await waiting.GetCurrentAsync("blocked", other, async pair =>
            {
                if (pair.ClientId == oldId)
                    active = (await service.ChangeAppAsync(Partner, "switch", revision, actor, Token)).Metadata.Credentials[1];
                return (pair.ClientId!, DateTime.UtcNow.AddHours(1));
            }, Token);
            Assert.Equal(next.ToString(), bearer);
            Assert.Equal(next, active.ClientId);
            Assert.True(other.HasActiveReplacement(Partner));
            Assert.Null(active.CheckedAt);
            Assert.Equal("synthetic-original", other.Read().Credentials[Partner].Value);
            await Read(next.ToString(), "synthetic-candidate");
            await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeOverrideAsync(Partner, active.Revision!.Value, actor, null, Token));
            var rotated = await service.ReplaceAsync(Partner, "synthetic-rotated", DateTimeOffset.UtcNow.AddDays(80),
                active.Revision!.Value, actor, "console", null, Token);
            Assert.Contains("client_id=" + next, transport.Forms.Last());
            var corrected = await service.ChangeOverrideAsync(Partner, rotated.Credentials[1].Revision!.Value, actor,
                DateTimeOffset.UtcNow.AddDays(65), Token);
            var current = corrected.Credentials[1].Revision!.Value;
            await service.CheckAsync(Partner, current, actor, Token);
            Assert.Contains("client_secret=synthetic-rotated", transport.Forms.Last());
            await Read(next.ToString(), "synthetic-rotated");
            transport.Refused = "synthetic-original";
            var refused = await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeAppAsync(Partner, "back", current, actor, Token));
            Assert.Equal("APP_PREVIOUS_REJECTED", refused.Code);
            Assert.DoesNotContain("synthetic-provider-private", refused.Message);
            Assert.Equal("synthetic-rotated", other.GetCurrent(Partner).Value);
            transport.Refused = null;
            var back = await service.ChangeAppAsync(Partner, "back", current, actor, Token);
            Assert.Null(back.Metadata.Credentials[1].CheckedAt);
            Assert.False(other.HasActiveReplacement(Partner));
            await Read(oldId, "synthetic-original");
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(f.Root, EncryptedClientSecretStore.FileName)));
            Assert.DoesNotContain("synthetic-", JsonSerializer.Serialize(f.Audit.Operations));
            return true;
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Partner_sign_in_retries_at_most_twice_when_the_shared_file_changes(int changes)
    {
        using var f = Fixture();
        using var cache = new PartnerCenterTokenCache();
        var attempts = 0;
        Task<string> SignIn() => cache.GetCurrentAsync("partner", f.Store, async _ =>
        {
            if (++attempts <= changes) await f.ReplaceAsync(ClientSecretKeys.AzureAd, "staff-" + attempts);
            return ("token-" + attempts, DateTime.UtcNow.AddHours(1));
        }, Token);
        if (changes == 3)
            Assert.Equal("APP_CHANGED", (await Assert.ThrowsAsync<ClientSecretException>(SignIn)).Code);
        else
            Assert.Equal("token-" + (changes + 1), await SignIn());
        Assert.Equal(Math.Min(changes + 1, 3), attempts);
    }

    [Fact]
    public async Task A_contended_device_table_returns_a_retryable_conflict()
    {
        await db.UseDatabaseAsync(async writer =>
        {
            await using var tx = await writer.Database.BeginTransactionAsync(Token);
            await writer.Database.ExecuteSqlRawAsync("LOCK TABLE autopilot_batches IN ROW EXCLUSIVE MODE", Token);
            return await db.UseDatabaseAsync(async reader =>
            {
                using var f = Fixture();
                var checks = new AppReplacementChecks(reader, null!, f.Configuration, db.Factory.Services);
                var error = await Assert.ThrowsAsync<ClientSecretException>(() => checks.GuardDevicesAsync(Token));
                Assert.Equal(409, error.StatusCode);
                Assert.Contains("Nothing changed. Try again shortly.", error.Message);
                Assert.Null(reader.Database.CurrentTransaction);
                return true;
            });
        });
    }

    [Fact]
    public async Task Running_work_blocks_the_switch_inside_the_lock_and_unknown_results_are_only_counted()
    {
        using var f = Fixture();
        using var transport = new Transport();
        using var adapter = new PartnerCenterAdapter(transport, f.Configuration, NullLogger<PartnerCenterAdapter>.Instance,
            f.Store, new PartnerCenterTokenCache());
        using var services = new ServiceCollection().AddSingleton<IPartnerCenterAdapter>(adapter).BuildServiceProvider();
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, services));
            var prepared = await service.ChangeAppAsync(Partner, "prepare", f.Revision(), actor, Token,
                Guid.NewGuid(), "synthetic-candidate", DateTimeOffset.UtcNow.AddDays(10));
            var revision = prepared.Metadata.Credentials[1].Revision!.Value;
            var batch = new AutopilotBatch { Id = Guid.NewGuid(), Status = "importing", StoragePath = "moves/test" };
            var row = new AutopilotDevice { Id = Guid.NewGuid(), BatchId = batch.Id, ImportStatus = "failed" };
            database.AddRange(batch, row);
            async Task Blocked()
            {
                await database.SaveChangesAsync(Token);
                var ex = await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeAppAsync(Partner, "switch", revision, actor, Token));
                Assert.Equal("APP_DEVICES_BUSY", ex.Code);
                Assert.Equal("bootstrap-partner", f.Store.GetCurrent(Partner).Value);
            }
            async Task Unknown(int count)
            {
                await database.SaveChangesAsync(Token);
                var impact = (await service.ChangeAppAsync(Partner, "review", revision, actor, Token)).Impact!;
                Assert.Equal((0, count), (impact.DeviceOperations, impact.UnknownDeviceOperations));
            }
            await Blocked();
            batch.Status = "failed";
            row.GraphImportId = new MoveState(1, "provider", "device", "from", "to", false, false) { Step = "unconfirmed" }.Encode();
            await Unknown(1);
            row.GraphImportId = null;
            row.UserErrorReason = DeviceOperations.Unknown;
            await Unknown(1);
            batch.StoragePath = "uploads/test";
            await RecordUpload("requested");
            await Blocked();
            await database.AuditEvents.Where(e => e.TargetId == batch.Id)
                .ExecuteUpdateAsync(e => e.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddHours(-2)), Token);
            await Unknown(1);
            await RecordUpload("failure");
            await Unknown(1);

            Task RecordUpload(string status) => new AuditService(database).WriteAsync(null, null,
                "autopilot.partner_center.devices.uploaded", "AutopilotBatch", batch.Id, status, new { }, Token);
            var removal = Guid.NewGuid();
            var audit = new AuditService(database);
            async Task Record(string status) => await audit.WriteAsync(null, null, "autopilot.partner_center.devices.removed",
                "PartnerCenterDeviceGroupDelete", removal, status, new { results = new[] { new { Status = "unconfirmed" } } }, Token);
            await Record("requested");
            await Blocked();
            await database.AuditEvents.Where(e => e.TargetId == removal)
                .ExecuteUpdateAsync(e => e.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddHours(-2)), Token);
            await Unknown(2);
            await Record("failure");
            await Unknown(2);
            var switched = await service.ChangeAppAsync(Partner, "switch", revision, actor, Token);
            var activeRevision = switched.Metadata.Credentials[1].Revision!.Value;
            batch.StoragePath = "moves/test";
            batch.Status = "importing";
            await database.SaveChangesAsync(Token);
            Assert.Equal("APP_DEVICES_BUSY", (await Assert.ThrowsAsync<ClientSecretException>(() =>
                service.ChangeAppAsync(Partner, "back", activeRevision, actor, Token))).Code);

            using var provider = new ServiceCollection().AddSingleton(service).AddSingleton(database).BuildServiceProvider();
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            Console.SetOut(output);
            try
            {
                async Task Command(string command, string key, params string[] extra)
                {
                    output.GetStringBuilder().Clear();
                    Assert.Equal(0, await ClientSecretCommand.RunAsync(
                        ["--client-secrets", command, key, "--reason", "Recovery", .. extra], provider));
                    Assert.Contains("Running device operations: 1.", output.ToString());
                    Assert.Contains("Device operations with an unknown result: 1.", output.ToString());
                    Assert.Contains("Keep the previous app until you have checked those devices in Partner Center.", output.ToString());
                }
                await Command("review", Partner);
                Assert.Equal("reviewed", f.Audit.Phases.Last());
                await Command("force-back", Partner, "--revision", activeRevision.ToString());
                Assert.Equal("bootstrap-partner", f.Store.GetCurrent(Partner).Value);
                await f.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-staff");
                File.WriteAllText(Path.Combine(f.Root, EncryptedClientSecretStore.AppFile), "corrupt");
                await Command("clear", "all");
                Assert.Equal("bootstrap-sign-in", f.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
            }
            finally
            {
                Console.SetOut(originalOutput);
                batch.Status = "failed";
                await database.SaveChangesAsync(Token);
            }
            return true;
        });
    }

    [Fact]
    public async Task Real_api_rejects_reserved_ids_and_redacts_audit_and_responses()
    {
        using var f = Fixture();
        using var transport = new Transport();
        using var admin = await db.AddPartnerAsync();
        using var host = db.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("PartnerCenter:TenantId", f.Configuration["PartnerCenter:TenantId"]);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(f.Store);
                services.AddSingleton<IHttpClientFactory>(transport);
            });
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        const string path = "/api/v1/admin/client-secrets";
        var id = Guid.NewGuid();
        async Task<Guid> Revision(int index) => (await client.GetFromJsonAsync<JsonElement>(path, Token))
            .GetProperty("credentials")[index].GetProperty("revision").GetGuid();
        async Task<HttpResponseMessage> Prepare(string key, Guid candidate) => await client.PostAsJsonAsync(path + "/" + key + "/app/prepare",
            new { expectedRevision = await Revision(key == Partner ? 1 : 2), clientId = candidate, value = "synthetic-private", expiresAt = DateTimeOffset.UtcNow.AddDays(60) }, Token);
        foreach (var field in new[] { "AzureAd:ClientId", "PartnerCenter:ClientId", "CUSTOMER_PORTAL_CLIENT_ID" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Prepare(Customer, Guid.Parse(f.Configuration[field]!))).StatusCode);
        transport.Refused = "synthetic-private";
        var rejection = await Prepare(Customer, id);
        Assert.Equal(HttpStatusCode.BadRequest, rejection.StatusCode);
        var message = await rejection.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain(id.ToString(), message);
        Assert.DoesNotContain("synthetic-", message);
        Assert.DoesNotMatch(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-", message);
        transport.Refused = null;
        var response = await Prepare(Customer, id);
        response.EnsureSuccessStatusCode();
        Assert.DoesNotContain("synthetic-", await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.BadRequest, (await Prepare(Partner, id)).StatusCode);
        foreach (var step in new[] { "review", "switch", "finish" })
        {
            var result = await client.PostAsJsonAsync(path + "/" + Customer + "/app/" + step, new { expectedRevision = await Revision(2) }, Token);
            result.EnsureSuccessStatusCode();
            Assert.DoesNotContain("synthetic-", await result.Content.ReadAsStringAsync(Token));
        }
        Assert.Equal(id, f.Store.CustomerId());
        var events = await db.UseDatabaseAsync(database => database.AuditEvents.Where(e => e.Action.StartsWith("client_secret.")).ToListAsync(Token));
        Assert.Contains(events, e => e.Action == "client_secret.success");
        Assert.Contains(events, e => e.Action == "client_secret.reviewed" && e.Result == "success");
        Assert.Equal("Reviewed an app replacement.", ActivityActions.All["client_secret.reviewed"].Message);
        Assert.All(events, e =>
        {
            Assert.NotNull(e.UserId);
            Assert.DoesNotContain("synthetic-", e.Detail);
            Assert.DoesNotContain(id.ToString(), e.Detail);
        });
    }

    [Fact]
    public async Task Only_ssh_can_force_back_with_a_reviewed_revision_and_the_exact_saved_pair()
    {
        using var f = Fixture();
        var original = f.Store.GetCurrent(Customer);
        await SwitchCustomerAsync(db, f, Guid.NewGuid());
        var changed = f.Store.CustomerId();
        f.Configuration[Customer] = "different-bootstrap";
        using var transport = new Transport { Refused = "synthetic-portal" };
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, db.Factory.Services));
            using var provider = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
            var revision = (await service.GetMetadataAsync(Token)).Credentials[2].Revision!.Value;
            await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeAppAsync(Customer, "force-back", revision, actor, Token));
            Task<int> Run(string command, Guid reviewed) => ClientSecretCommand.RunAsync(
                ["--client-secrets", command, Customer, "--reason", $"Synthetic recovery {changed} {Guid.NewGuid():N}", "--revision", reviewed.ToString()], provider);
            Assert.Equal(1, await Run("back", revision));
            Assert.Equal(1, await Run("force-back", Guid.NewGuid()));
            Assert.Equal(changed, f.Store.CustomerId());
            Assert.Equal(0, await Run("force-back", revision));
            Assert.Equal(original.Value, f.Store.GetCurrent(Customer).Value);
            Assert.Equal(original.ClientId, f.Store.GetCurrent(Customer).ClientId);
            Assert.Equal("break-glass", f.Audit.Operations.Last().Source);
            Assert.EndsWith("Synthetic recovery [ID] [ID]", f.Audit.Operations.Last().Reason);
            Assert.Single(transport.Forms);
            return true;
        });
    }

    [Fact]
    public async Task A_damaged_customer_file_blocks_back_but_not_force_back_for_Partner_Center()
    {
        using var f = Fixture();
        var original = f.Store.GetCurrent(Partner);
        using var transport = new Transport();
        using var adapter = new PartnerCenterAdapter(transport, f.Configuration, NullLogger<PartnerCenterAdapter>.Instance,
            f.Store, new PartnerCenterTokenCache());
        using var services = new ServiceCollection().AddSingleton<IPartnerCenterAdapter>(adapter).BuildServiceProvider();
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, services));
            var prepared = await service.ChangeAppAsync(Partner, "prepare", f.Revision(), actor, Token,
                Guid.NewGuid(), "synthetic-new", DateTimeOffset.UtcNow.AddDays(30));
            var switched = await service.ChangeAppAsync(Partner, "switch", prepared.Metadata.Credentials[1].Revision!.Value, actor, Token);
            var revision = switched.Metadata.Credentials[1].Revision!.Value;
            File.WriteAllText(Path.Combine(f.Root, EncryptedClientSecretStore.CustomerFile), "damaged");
            Assert.Equal("CREDENTIAL_STORE_UNREADABLE", (await Assert.ThrowsAsync<ClientSecretException>(() =>
                service.ChangeAppAsync(Partner, "back", revision, actor, Token))).Code);
            Assert.Equal("synthetic-new", f.Store.GetCurrent(Partner).Value);
            await service.ChangeAppAsync(Partner, "force-back", revision, null, Token, recoveryReason: "Recovery");
            Assert.Equal(original.Value, f.Store.GetCurrent(Partner).Value);
            Assert.EndsWith("app IDs not compared", f.Audit.Operations.Last().Reason);
            return true;
        });
    }

    [Fact]
    public async Task Partner_preparation_requires_a_readable_customer_id_for_comparison()
    {
        using var f = Fixture();
        Directory.CreateDirectory(f.Root);
        File.WriteAllText(Path.Combine(f.Root, EncryptedClientSecretStore.CustomerFile), "damaged");
        var error = await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.ChangeAppAsync(
            Partner, "prepare", f.Revision(), actor, Token, Guid.NewGuid(), "candidate", DateTimeOffset.UtcNow.AddDays(30)));
        Assert.Equal("CREDENTIAL_STORE_UNREADABLE", error.Code);
        Assert.Contains("original Customer Portal file", error.Message);
        Assert.Empty(f.Audit.Phases);
    }

    [Theory]
    [InlineData(Customer, "back")]
    [InlineData(Customer, "finish")]
    [InlineData(Partner, "back")]
    [InlineData(Partner, "finish")]
    public async Task Active_pair_remains_manageable_with_an_unreadable_original(string key, string finalStep)
    {
        using var f = Fixture();
        var original = f.Store.GetCurrent(key);
        var next = Guid.NewGuid();
        var customer = key == Customer;
        var index = customer ? 2 : 1;
        var file = Path.Combine(f.Root, customer ? EncryptedClientSecretStore.CustomerFile : EncryptedClientSecretStore.FileName);
        using var transport = new Transport();
        using var adapter = new PartnerCenterAdapter(transport, f.Configuration, NullLogger<PartnerCenterAdapter>.Instance,
            f.Store, new PartnerCenterTokenCache());
        using var services = new ServiceCollection().AddSingleton<IPartnerCenterAdapter>(adapter).BuildServiceProvider();
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, services));
            var prepared = await service.ChangeAppAsync(key, "prepare", f.Revision(customer), actor, Token,
                next, "synthetic-new", DateTimeOffset.UtcNow.AddDays(30));
            var switched = await service.ChangeAppAsync(key, "switch", prepared.Metadata.Credentials[index].Revision!.Value, actor, Token);
            var revision = switched.Metadata.Credentials[index].Revision!.Value;
            File.WriteAllText(file, "damaged");
            var status = (await service.GetMetadataAsync(Token)).Credentials[index];
            Assert.True(status.Replacement!.OriginalUnreadable);
            Assert.False(status.Unreadable);
            Assert.Equal(revision, status.Revision);
            await service.CheckAsync(key, revision, actor, Token);
            Assert.Equal("synthetic-new", f.Validator.LastValidated);
            var kept = await Assert.ThrowsAsync<ClientSecretException>(() => service.ClearAppAsync(key, "Recovery", Token));
            Assert.Contains("was kept", kept.Message);
            Assert.Equal("synthetic-new", f.Store.GetCurrent(key).Value);
            if (customer)
            {
                // The app came from the lost file and the installation has none of its own.
                var (id, secret) = (f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"], f.Configuration[Customer]);
                f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = f.Configuration[Customer] = null;
                File.Delete(file);
                Assert.Equal("APP_NOT_CONFIGURED", (await Assert.ThrowsAsync<ClientSecretException>(() =>
                    service.ClearAppAsync(key, "Recovery", Token))).Code);
                Assert.Equal("synthetic-new", f.Store.GetCurrent(key).Value);
                (f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"], f.Configuration[Customer]) = (id, secret);
                File.WriteAllText(file, "damaged");
            }
            var expiry = DateTimeOffset.UtcNow.AddDays(60);
            var rotated = await service.ReplaceAsync(key, "synthetic-rotated", expiry, revision, actor, "console", null, Token, customer ? next : null);
            var corrected = await service.ChangeOverrideAsync(key, rotated.Credentials[index].Revision!.Value, actor, expiry.AddDays(1), Token);
            Assert.Equal(expiry.AddDays(1), corrected.Credentials[index].ExpiresAt);
            var result = await service.ChangeAppAsync(key, finalStep, corrected.Credentials[index].Revision!.Value, actor, Token);
            Assert.True(result.Metadata.Credentials[index].Replacement!.OriginalUnreadable);
            Assert.Equal(finalStep == "back" ? original.Value : "synthetic-rotated", f.Store.GetCurrent(key).Value);
            Assert.Equal("damaged", File.ReadAllText(file));
            return true;
        });
    }

    [Fact]
    public async Task A_damaged_app_journal_is_discarded_only_after_audit_and_a_readable_snapshot()
    {
        using var f = Fixture();
        var next = Guid.NewGuid();
        await SwitchCustomerAsync(db, f, next);
        var journal = Path.Combine(f.Root, "app-replacements.pending.json");
        var file = Path.Combine(f.Root, EncryptedClientSecretStore.AppFile);
        var original = File.ReadAllBytes(file);
        File.WriteAllText(journal, "damaged");
        f.Audit.FailPhase = "recovery_from_unreadable_store";
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.GetMetadataAsync(Token));
        Assert.True(File.Exists(journal));
        f.Audit.FailPhase = null;
        Assert.Equal(next, (await f.Service.GetMetadataAsync(Token)).Credentials[2].ClientId);
        Assert.Equal("recovery_from_unreadable_store", f.Audit.Phases.Last());
        Assert.False(File.Exists(journal));
        Assert.Equal(original, File.ReadAllBytes(file));
        using var empty = Fixture();
        Directory.CreateDirectory(empty.Root);
        var only = Path.Combine(empty.Root, "app-replacements.pending.json");
        File.WriteAllText(only, "damaged");
        Assert.True((await empty.Service.GetMetadataAsync(Token)).Credentials[2].Unreadable);
        Assert.True(File.Exists(only));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("active")]
    [InlineData("finished")]
    public async Task Clear_app_never_removes_an_original_override_or_another_replacement(string state)
    {
        using var f = Fixture();
        using var transport = new Transport();
        using var adapter = new PartnerCenterAdapter(transport, f.Configuration, NullLogger<PartnerCenterAdapter>.Instance,
            f.Store, new PartnerCenterTokenCache());
        using var services = new ServiceCollection().AddSingleton<IPartnerCenterAdapter>(adapter).BuildServiceProvider();
        await f.ReplaceAsync(Partner, "synthetic-original");
        await SwitchCustomerAsync(db, f, Guid.NewGuid());
        var customer = f.Store.CustomerId();
        await db.UseDatabaseAsync(async database =>
        {
            var service = new ClientSecretRotationService(f.Store, f.Validator, f.Audit,
                new AppReplacementChecks(database, transport, f.Configuration, services));
            using var provider = new ServiceCollection().AddSingleton(service).AddSingleton(database).BuildServiceProvider();
            var revision = (await service.GetMetadataAsync(Token)).Credentials[1].Revision!.Value;
            var result = await service.ChangeAppAsync(Partner, "prepare", revision, actor, Token, Guid.NewGuid(),
                "synthetic-partner", DateTimeOffset.UtcNow.AddDays(30));
            if (state != "prepared")
                result = await service.ChangeAppAsync(Partner, "switch", result.Metadata.Credentials[1].Revision!.Value, actor, Token);
            if (state == "finished")
            {
                var finished = await service.ChangeAppAsync(Partner, "finish", result.Metadata.Credentials[1].Revision!.Value, actor, Token);
                var refused = await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeAppAsync(Partner, "prepare",
                    finished.Metadata.Credentials[1].Revision!.Value, actor, Token,
                    Guid.Parse(f.Configuration["PartnerCenter:ClientId"]!), "synthetic-again", DateTimeOffset.UtcNow.AddDays(30)));
                Assert.Equal("CREDENTIAL_CLIENT_ID_INVALID", refused.Code);
                Assert.Contains("original app", refused.Message);
            }
            var error = await Assert.ThrowsAsync<ClientSecretException>(() => service.ClearAsync(Partner, "Recovery", Token));
            Assert.Contains("clear-app", error.Message);
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(0, await ClientSecretCommand.RunAsync(["--client-secrets", "clear-app", Partner, "--reason", "Recovery"], provider));
                Assert.Equal("synthetic-original", f.Store.GetCurrent(Partner).Value);
                Assert.Equal(customer, f.Store.CustomerId());
            }
            await service.ClearAsync(Partner, "Recovery", Token);
            Assert.Equal("bootstrap-partner", f.Store.GetCurrent(Partner).Value);
            Assert.Equal(customer, f.Store.CustomerId());
            return true;
        });
    }

    [Fact]
    public async Task Interrupted_changes_reconcile_on_either_side_of_publication_and_corruption_fails_closed()
    {
        using var f = Fixture();
        using var transport = new Transport();
        await db.UseDatabaseAsync(async database =>
        {
            var checks = new AppReplacementChecks(database, transport, f.Configuration, db.Factory.Services);
            ClientSecretRotationService Restart() => new(new EncryptedClientSecretStore(f.Configuration), f.Validator, f.Audit, checks);
            var original = f.Store.CustomerId();
            var next = Guid.NewGuid();
            var result = await Restart().ChangeAppAsync(Customer, "prepare", f.Revision(true), actor, Token,
                next, "synthetic-private", DateTimeOffset.UtcNow.AddDays(20));
            var revision = result.Metadata.Credentials[2].Revision!.Value;
            foreach (var phase in new[] { "prepare", "success" })
            {
                f.Audit.FailPhase = phase;
                await Assert.ThrowsAsync<ClientSecretException>(() => Restart().ChangeAppAsync(Customer, "switch", revision, actor, Token));
                f.Audit.FailPhase = null;
                var recovered = await Restart().GetMetadataAsync(Token);
                var published = phase == "success";
                Assert.Equal(published ? "success" : "interrupted", f.Audit.Phases.Last());
                Assert.Equal(published ? next : original, recovered.Credentials[2].ClientId);
                Assert.Equal(published ? "synthetic-private" : "synthetic-portal", f.Store.GetCurrent(Customer).Value);
            }
            var file = Path.Combine(f.Root, EncryptedClientSecretStore.AppFile);
            Assert.DoesNotContain("synthetic-", File.ReadAllText(file));
            File.WriteAllText(file, "damaged");
            Assert.Null(f.Store.CustomerId());
            Assert.Throws<ClientSecretException>(() => f.Store.GetCurrent(Partner));
            Assert.Equal("bootstrap-sign-in", f.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
            Assert.Equal("unreadable", (await Restart().GetMetadataAsync(Token)).Credentials[2].Replacement?.State);
            await Restart().ClearAsync("apps", "Recovery", Token);
            Assert.Equal(original, f.Store.CustomerId());
            return true;
        });
    }
}
