using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ClientSecretRotationTests
{
    [Fact]
    public async Task Rejected_checks_are_audited_and_cannot_leave_earlier_acceptance_on_display()
    {
        using var f = new RotationFixture();
        var key = ClientSecretKeys.AzureAd;
        var token = TestContext.Current.CancellationToken;
        var replaced = await f.ReplaceAsync(key, Guid.NewGuid().ToString());
        Assert.NotNull(replaced.Credentials[0].CheckedAt);
        f.Validator.Reject = true;
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.CheckAsync(key, replaced.Revision, Guid.NewGuid(), token));
        Assert.Equal("validation_failed", f.Audit.Phases.Last());
        var after = await f.Service.GetMetadataAsync(token);
        Assert.Equal(replaced.Revision, after.Revision);
        Assert.Null(after.Credentials[0].CheckedAt);
        Assert.Equal("override", after.Credentials[0].Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Access_seen_while_a_secret_is_checked_never_counts_for_the_new_one(bool installation)
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var result = await f.ReplaceAsync(ClientSecretKeys.AzureAd, Guid.NewGuid().ToString());
        if (installation) result = await f.Service.ChangeOverrideAsync(ClientSecretKeys.AzureAd, result.Revision, Guid.NewGuid(), null, token);
        Assert.True(result.Credentials[0].ChangedAt > f.Validator.SeenDuring);
        Assert.Equal(result.Credentials[0].ChangedAt, (await f.Service.GetMetadataAsync(token)).Credentials[0].ChangedAt);
    }

    [Fact]
    public async Task Installation_binding_uses_a_dedicated_derived_key()
    {
        using var f = new RotationFixture();
        const string key = ClientSecretKeys.AzureAd;
        await f.Service.ChangeOverrideAsync(key, f.Revision(), Guid.NewGuid(), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256,
            Convert.FromBase64String(f.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]!), 32,
            info: "styrimp:client-secret-bindings:v1"u8.ToArray());
        var message = System.Text.Encoding.UTF8.GetBytes($"styrimp:installation-expiry:v1\0{key}\0\0{f.Configuration[key]}");
        Assert.True(CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(derived, message),
            f.Store.Read().InstallationDates[key].Binding));
    }

    [Fact]
    public async Task Invalid_reminders_do_not_hide_an_override_or_a_valid_sibling_date()
    {
        using var f = new RotationFixture();
        const string key = ClientSecretKeys.AzureAd;
        var token = TestContext.Current.CancellationToken;
        var date = DateTimeOffset.UtcNow.AddDays(6);
        await f.Service.ChangeOverrideAsync(key, f.Revision(), Guid.NewGuid(), date, token);
        await f.ReplaceAsync(ClientSecretKeys.PartnerCenter, Guid.NewGuid().ToString());
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonSerializer.SerializeToNode(f.Store.Read(), options)!;
        var entries = payload["installationDates"]!;
        entries[ClientSecretKeys.PartnerCenter] = "invalid";
        ClientSecretPayload Read() => JsonSerializer.Deserialize<ClientSecretPayload>(payload, options)!;
        Assert.Equal(date, f.Store.Metadata(Read(), DateTimeOffset.UtcNow).Credentials[0].ExpiresAt);
        f.Configuration[key + "_EXPIRY"] = "01.01.2031";
        foreach (var field in new[] { "expiresAt", "binding" })
        {
            var original = entries[key]![field]!.DeepClone();
            entries[key]![field] = "invalid";
            f.Store.Publish(Read());
            var status = await f.Service.GetMetadataAsync(token);
            Assert.Null(status.Credentials[0].ExpiresAt);
            Assert.Equal("override", status.Credentials[1].Source);
            entries[key]![field] = original;
        }
        payload["installationDates"] = null;
        Assert.Empty(Read().InstallationDates);
    }

    [Theory]
    [InlineData(ClientSecretKeys.AzureAd, 0)]
    [InlineData(ClientSecretKeys.PartnerCenter, 1)]
    [InlineData(ClientSecretKeys.Customer, 2)]
    public async Task Installation_date_follows_only_the_same_secret_across_override_and_recovery(string key, int index)
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var customer = key == ClientSecretKeys.Customer;
        Guid? id = customer ? Guid.NewGuid() : null;
        if (customer) f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = id.ToString();
        f.Configuration[key] = Guid.NewGuid().ToString();
        f.Configuration[key + "_EXPIRY"] = "31.02.2032";
        Assert.Null((await f.Service.GetMetadataAsync(token)).Credentials[index].ExpiresAt);
        f.Configuration[key + "_EXPIRY"] = "31.03.2032";
        Assert.Equal(new DateTimeOffset(2032, 3, 31, 21, 59, 59, 999, TimeSpan.Zero),
            (await f.Service.GetMetadataAsync(token)).Credentials[index].ExpiresAt);
        var date = DateTimeOffset.UtcNow.AddDays(-1);
        var actor = Guid.NewGuid();
        var initial = f.Revision(customer);
        var recorded = (await f.Service.ChangeOverrideAsync(key, initial, actor, date, token)).Credentials[index];
        Assert.True(recorded.Expired && recorded.ExpiresSoon);
        Assert.Equal("environment", recorded.Source);
        Assert.Null(recorded.CheckedAt);
        Assert.Empty(f.Store.Read(customer).Credentials);
        Assert.Equal(Guid.Empty, f.Store.Read(!customer).Revision);
        Assert.Equal(["prepare", "success"], f.Audit.Phases);
        Assert.Equal(0, f.Validator.Calls);
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.ChangeOverrideAsync(key, initial, actor, date, token));
        var replaced = await f.Service.ReplaceAsync(key, Guid.NewGuid().ToString(), date.AddDays(80),
            recorded.Revision!.Value, actor, "console", null, token, id);
        Assert.False(replaced.Credentials[index].Expired);
        var restored = (await f.Service.ChangeOverrideAsync(key, replaced.Credentials[index].Revision!.Value,
            actor, null, token)).Credentials[index];
        Assert.Equal(date, restored.ExpiresAt);
        Assert.NotNull(restored.CheckedAt);
        f.Configuration[key] = Guid.NewGuid().ToString();
        var changed = (await f.Service.GetMetadataAsync(token)).Credentials[index];
        Assert.Equal(new DateTimeOffset(2032, 3, 31, 21, 59, 59, 999, TimeSpan.Zero), changed.ExpiresAt);
        f.Configuration[key + "_EXPIRY"] = null;
        Assert.Null((await f.Service.GetMetadataAsync(token)).Credentials[index].ExpiresAt);
        Assert.Null(changed.CheckedAt);
        Assert.DoesNotContain("binding", JsonSerializer.Serialize(new { changed, f.Audit.Operations }), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Changing_only_the_installation_app_id_invalidates_only_customer_edits()
    {
        using var f = new RotationFixture();
        f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = Guid.NewGuid().ToString();
        f.Configuration[ClientSecretKeys.Customer] = Guid.NewGuid().ToString();
        var staff = f.Revision();
        var customer = f.Revision(true);
        f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = Guid.NewGuid().ToString();
        Assert.Equal(staff, f.Revision());
        var error = await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.ChangeOverrideAsync(
            ClientSecretKeys.Customer, customer, Guid.NewGuid(), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));
        Assert.Equal("CREDENTIAL_REVISION_CONFLICT", error.Code);
        Assert.Empty(f.Store.Read(true).InstallationDates);
    }

    [Fact]
    public async Task Damaged_activation_does_not_hide_other_times_or_prevent_sign_in()
    {
        using var f = new RotationFixture();
        await f.ReplaceAsync(ClientSecretKeys.AzureAd, Guid.NewGuid().ToString());
        var payload = f.Store.Read();
        var now = DateTimeOffset.UtcNow;
        payload.InstallationActivations = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            [ClientSecretKeys.AzureAd] = 123,
            [ClientSecretKeys.PartnerCenter] = now
        });
        f.Store.Publish(payload);
        var read = f.Store.Read();
        Assert.Null(read.ActivationTime(ClientSecretKeys.AzureAd));
        Assert.Equal(now, read.ActivationTime(ClientSecretKeys.PartnerCenter));
        Assert.Equal("override", f.Store.Metadata(read, now).Credentials[0].Source);
    }

    [Theory]
    [InlineData("console")]
    [InlineData("single")]
    [InlineData("all")]
    public async Task Only_ssh_can_restore_another_customer_app_and_start_a_new_access_window(string method)
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        const string key = ClientSecretKeys.Customer;
        var installed = Guid.NewGuid();
        // Simulate a legacy override that predates the installation pair.
        await f.Service.ReplaceAsync(key, Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(10),
            f.Revision(true), null, "console", null, token, Guid.NewGuid());
        f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = installed.ToString();
        f.Configuration[key] = Guid.NewGuid().ToString();
        var saved = await f.Service.GetMetadataAsync(token);
        var before = DateTimeOffset.UtcNow;
        if (method == "console")
        {
            var error = await Assert.ThrowsAsync<ClientSecretException>(() =>
                f.Service.ChangeOverrideAsync(key, saved.Credentials[2].Revision!.Value, Guid.NewGuid(), null, token));
            Assert.Equal(("APP_REPLACEMENT_REQUIRED", 409), (error.Code, error.StatusCode));
            Assert.Equal(saved.Credentials[2].ClientId, f.Store.CustomerId());
            Assert.Equal(1, f.Validator.Calls);
            return;
        }
        await f.Service.ClearAsync(method == "all" ? "all" : key, "Recovery", token);
        var after = DateTimeOffset.UtcNow;
        var restarted = new EncryptedClientSecretStore(f.Configuration);
        var restored = restarted.Metadata(restarted.Read(true), after, true).Credentials.Single();
        Assert.Equal(installed, restored.ClientId);
        Assert.NotNull(restored.ChangedAt);
        Assert.InRange(restored.ChangedAt.Value, before, after);
        var edited = await f.Service.ChangeOverrideAsync(key, restored.Revision!.Value, Guid.NewGuid(), after.AddDays(5), token);
        Assert.Equal(restored.ChangedAt, edited.Credentials[2].ChangedAt);
    }

    [Fact]
    public async Task Customer_store_reconciles_independently_and_preserves_released_staff_bytes()
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var installed = Guid.NewGuid();
        var saved = installed;
        f.Configuration["CustomerPortal:ClientId"] = installed.ToString();
        Assert.Null(f.Store.CustomerId());
        f.Configuration["CustomerPortal:ClientSecret"] = "synthetic-installation";
        Assert.Equal(installed, f.Store.CustomerId());
        await f.ReplaceAsync(ClientSecretKeys.AzureAd, "staff-override");
        var staff = Path.Combine(f.Root, EncryptedClientSecretStore.FileName);
        var original = File.ReadAllBytes(staff);
        var customer = Path.Combine(f.Root, EncryptedClientSecretStore.CustomerFile);
        f.Audit.FailPhase = "success";
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.ReplaceAsync(ClientSecretKeys.Customer,
            "customer-override", DateTimeOffset.UtcNow.AddDays(10), f.Revision(true), null, "console", null, token, saved));
        Assert.NotNull(f.Store.ReadPending(true));
        Assert.Null(f.Store.ReadPending());
        Assert.Equal(saved, f.Store.CustomerId());
        Assert.Equal(original, File.ReadAllBytes(staff));
        Assert.DoesNotContain("customer-override", File.ReadAllText(customer));
        f.Audit.FailPhase = null;
        var status = (await f.Service.GetMetadataAsync(token)).Credentials[2];
        Assert.Null(f.Store.ReadPending(true));
        Assert.True(status.ExpiresSoon && status.InstallationAvailable);
        Assert.Equal(saved, status.ClientId);
        Assert.Equal("success", f.Audit.Phases.Last());
        var revision = status.Revision!.Value;
        f.Validator.Reject = true;
        await Assert.ThrowsAsync<ClientSecretException>(() =>
            f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, revision, Guid.NewGuid(), null, token));
        Assert.Equal(saved, f.Store.CustomerId());
        f.Validator.Reject = false;
        await f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, revision, Guid.NewGuid(), null, token);
        Assert.Equal("synthetic-installation", f.Validator.LastValidated);
        Assert.Equal(installed, f.Store.CustomerId());
        Assert.Equal(original, File.ReadAllBytes(staff));
    }

    [Fact]
    public async Task Swapped_or_damaged_files_disable_only_the_affected_app_and_clear_all_repairs_both()
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        f.Configuration["CustomerPortal:ClientId"] = id.ToString();
        f.Configuration["CustomerPortal:ClientSecret"] = "synthetic-installation";
        await f.ReplaceAsync(ClientSecretKeys.AzureAd, "staff-override");
        await f.Service.ReplaceAsync(ClientSecretKeys.Customer, "customer-override", DateTimeOffset.UtcNow.AddDays(10),
            f.Revision(true), null, "console", null, token, id);
        var staff = Path.Combine(f.Root, EncryptedClientSecretStore.FileName);
        var customer = Path.Combine(f.Root, EncryptedClientSecretStore.CustomerFile);
        var original = File.ReadAllBytes(staff);
        File.Copy(customer, staff, true);
        Assert.Throws<ClientSecretException>(() => f.Store.Read());
        Assert.Equal(id, f.Store.CustomerId());
        Assert.True((await f.Service.GetMetadataAsync(token)).Credentials[0].Unreadable);
        await f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, f.Revision(true),
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(60), token);
        File.WriteAllBytes(staff, original);
        File.Copy(staff, customer, true);
        Assert.Null(f.Store.CustomerId());
        Assert.True((await f.Service.GetMetadataAsync(token)).Credentials[2].Unreadable);
        Assert.Equal("staff-override", f.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        await f.ReplaceAsync(ClientSecretKeys.PartnerCenter, "partner-override");
        File.WriteAllText(staff, "damaged");
        File.WriteAllText(Path.Combine(f.Root, "customer-app.pending.json"), "damaged");
        await f.Service.ClearAsync("all", "Recovery", token);
        Assert.Empty(f.Store.Read().Credentials);
        Assert.Empty(f.Store.Read(true).Credentials);
        Assert.Null(f.Store.ReadPending(true));
        Assert.NotNull(f.Store.CustomerId());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task An_unreadable_customer_app_can_be_removed_without_touching_staff_overrides(bool console, bool journal)
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        await f.ReplaceAsync(ClientSecretKeys.AzureAd, "staff-override");
        var staff = Path.Combine(f.Root, EncryptedClientSecretStore.FileName);
        var original = File.ReadAllBytes(staff);
        Task Save(Guid revision) => f.Service.ReplaceAsync(ClientSecretKeys.Customer, "customer-override",
            DateTimeOffset.UtcNow.AddDays(60), revision, null, "console", null, token, Guid.NewGuid());
        await Save(f.Revision(true));
        var readable = f.Revision(true);
        File.WriteAllText(Path.Combine(f.Root, EncryptedClientSecretStore.CustomerFile), "damaged");
        if (journal) File.WriteAllText(Path.Combine(f.Root, "customer-app.pending.json"), "damaged");
        var shown = (await f.Service.GetMetadataAsync(token)).Credentials[2];
        Assert.True(shown.Unreadable);
        Task Change(Guid revision, DateTimeOffset? expiry = null) =>
            f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, revision, Guid.NewGuid(), expiry, token);
        Assert.Equal("CREDENTIAL_REVISION_CONFLICT", (await Assert.ThrowsAsync<ClientSecretException>(() => Change(readable))).Code);
        Assert.Equal("CREDENTIAL_STORE_UNREADABLE", (await Assert.ThrowsAsync<ClientSecretException>(() =>
            Change(shown.Revision!.Value, DateTimeOffset.UtcNow.AddDays(5)))).Code);
        if (console) await Change(shown.Revision!.Value);
        else await f.Service.ClearAsync(ClientSecretKeys.Customer, "Recovery", token);
        Assert.Contains("recovery_from_unreadable_store", f.Audit.Phases);
        Assert.Equal("success", f.Audit.Phases.Last());
        Assert.Empty(f.Store.Read(true).Credentials);
        Assert.Null(f.Store.ReadPending(true));
        Assert.Equal(original, File.ReadAllBytes(staff));
        await Save(f.Revision(true));
        Assert.NotNull(f.Store.CustomerId());
    }

    [Fact]
    public async Task A_damaged_journal_is_discarded_and_the_working_customer_app_stays()
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        await f.Service.ReplaceAsync(ClientSecretKeys.Customer, "customer-override", DateTimeOffset.UtcNow.AddDays(60),
            f.Revision(true), null, "console", null, token, id);
        var revision = f.Revision(true);
        var journal = Path.Combine(f.Root, "customer-app.pending.json");
        File.WriteAllText(journal, "damaged");
        f.Audit.FailPhase = "recovery_from_unreadable_store";
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.GetMetadataAsync(token));
        Assert.True(File.Exists(journal));
        f.Audit.FailPhase = null;
        var shown = (await f.Service.GetMetadataAsync(token)).Credentials[2];
        Assert.False(shown.Unreadable);
        Assert.Equal((id, revision), (shown.ClientId, shown.Revision));
        Assert.False(File.Exists(journal));
        Assert.Equal("recovery_from_unreadable_store", f.Audit.Phases.Last());
        // A change that meets the damaged journal first keeps its normal checks.
        File.WriteAllText(journal, "damaged");
        await f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, revision, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(90), token);
        Assert.Equal(id, f.Store.CustomerId());
        Assert.Equal("customer-override", f.Store.GetCurrent(ClientSecretKeys.Customer).Value);
    }

    [Fact]
    public async Task A_wrong_key_never_discards_the_journal_of_a_first_app()
    {
        using var f = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        f.Audit.FailPhase = "prepare";
        await Assert.ThrowsAsync<ClientSecretException>(() => f.Service.ReplaceAsync(ClientSecretKeys.Customer,
            "customer-override", DateTimeOffset.UtcNow.AddDays(60), f.Revision(true), null, "console", null, token, Guid.NewGuid()));
        f.Audit.FailPhase = null;
        var right = f.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"];
        f.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var wrong = new ClientSecretRotationService(new EncryptedClientSecretStore(f.Configuration), f.Validator, f.Audit);
        Assert.True((await wrong.GetMetadataAsync(token)).Credentials[2].Unreadable);
        Assert.DoesNotContain("recovery_from_unreadable_store", f.Audit.Phases);
        f.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"] = right;
        Assert.NotNull(f.Store.ReadPending(true));
        Assert.False((await f.Service.GetMetadataAsync(token)).Credentials[2].Unreadable);
        Assert.Equal("interrupted", f.Audit.Phases.Last());
        // An explicit repair may discard it.
        File.WriteAllText(Path.Combine(f.Root, "customer-app.pending.json"), "damaged");
        await f.Service.ChangeOverrideAsync(ClientSecretKeys.Customer, (await f.Service.GetMetadataAsync(token)).Credentials[2].Revision!.Value, Guid.NewGuid(), null, token);
        Assert.Null(f.Store.ReadPending(true));
    }

    [Fact]
    public async Task Unreadable_staff_secrets_still_need_the_explicit_clear_all()
    {
        using var f = new RotationFixture();
        await f.ReplaceAsync(ClientSecretKeys.AzureAd, "staff-override");
        File.WriteAllText(Path.Combine(f.Root, EncryptedClientSecretStore.FileName), "damaged");
        Assert.Equal("CREDENTIAL_STORE_UNREADABLE", (await Assert.ThrowsAsync<ClientSecretException>(() =>
            f.Service.ClearAsync(ClientSecretKeys.AzureAd, "Recovery", CancellationToken.None))).Code);
        Assert.Equal("CREDENTIAL_STORE_UNREADABLE", (await Assert.ThrowsAsync<ClientSecretException>(() =>
            f.Service.ChangeOverrideAsync(ClientSecretKeys.AzureAd, Guid.Empty, Guid.NewGuid(), null, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Encrypts_without_secret_fragments_and_survives_restart()
    {
        using var fixture = new RotationFixture();
        var result = await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement");
        var disk = File.ReadAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName));
        Assert.DoesNotContain("synthetic-replacement", disk);
        Assert.DoesNotContain("AZURE_AD_CLIENT_SECRET", disk);
        var restarted = new EncryptedClientSecretStore(fixture.Configuration);
        Assert.Equal("synthetic-replacement", restarted.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Equal(result.Revision, restarted.EditRevision(restarted.Read(), false));
        Assert.Equal(["prepare", "success"], fixture.Audit.Phases);
        Assert.DoesNotContain("synthetic-replacement", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task Tampered_existing_store_fails_closed_instead_of_using_environment()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement");
        var path = Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName);
        var json = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        var ciphertext = Convert.FromBase64String(json.GetProperty("ciphertext").GetString()!);
        ciphertext[0] ^= 1;
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            version = 1, nonce = json.GetProperty("nonce").GetString(),
            ciphertext = Convert.ToBase64String(ciphertext), tag = json.GetProperty("tag").GetString()
        }));
        var exception = Assert.Throws<ClientSecretException>(() => fixture.Store.GetCurrent(ClientSecretKeys.AzureAd));
        Assert.Equal("CREDENTIAL_STORE_UNREADABLE", exception.Code);
        Assert.DoesNotContain("bootstrap", exception.Message);
    }

    [Fact]
    public async Task Wrong_encryption_key_cannot_read_the_existing_store()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement");
        var wrongConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = fixture.Root,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["AZURE_AD_CLIENT_SECRET"] = "bootstrap"
        }).Build();
        Assert.Throws<ClientSecretException>(() => new EncryptedClientSecretStore(wrongConfig).Read());
    }

    [Fact]
    public async Task Failed_provider_validation_retains_current_revision_and_audits_failure()
    {
        using var fixture = new RotationFixture();
        var previous = await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-original");
        fixture.Validator.Reject = true;
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-rejected"));
        Assert.Equal(previous.Revision, fixture.Revision());
        Assert.Equal("synthetic-original", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Equal("validation_failed", fixture.Audit.Phases.Last());
    }

    [Fact]
    public async Task Switching_back_validates_the_bootstrap_value_and_preserves_the_override_on_any_failure()
    {
        using var fixture = new RotationFixture();
        const string key = ClientSecretKeys.AzureAd;
        var original = await fixture.ReplaceAsync(key, "synthetic-original");
        var token = TestContext.Current.CancellationToken;
        Task<ClientSecretsMetadata> Switch() => fixture.Service.ChangeOverrideAsync(key, original.Revision, Guid.NewGuid(), null, token);
        fixture.Validator.Reject = true;
        await Assert.ThrowsAsync<ClientSecretException>(Switch);
        Assert.Equal("bootstrap-sign-in", fixture.Validator.LastValidated);
        fixture.Validator.Reject = false;
        fixture.Audit.FailPhase = "prepare";
        await Assert.ThrowsAsync<ClientSecretException>(Switch);
        Assert.Equal("synthetic-original", fixture.Store.GetCurrent(key).Value);
        fixture.Audit.FailPhase = null;
        await Switch();
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(key).Value);
        Assert.Empty(fixture.Store.Read().Credentials);
    }

    [Fact]
    public async Task Failed_prepare_audit_never_activates_the_secret()
    {
        using var fixture = new RotationFixture();
        fixture.Audit.FailPhase = "prepare";
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement"));
        Assert.Equal(Guid.Empty, fixture.Store.Read().Revision);
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.NotNull(fixture.Store.ReadPending());
        fixture.Audit.FailPhase = null;
        await fixture.Service.GetMetadataAsync(CancellationToken.None);
        Assert.Null(fixture.Store.ReadPending());
        Assert.Contains("interrupted", fixture.Audit.Phases);
        Assert.DoesNotContain("success", fixture.Audit.Phases);
    }

    [Fact]
    public async Task Published_but_unconfirmed_change_is_reconciled_before_confirmation()
    {
        using var fixture = new RotationFixture();
        fixture.Audit.FailPhase = "success";
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement"));
        Assert.Equal("synthetic-replacement", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.NotNull(fixture.Store.ReadPending());
        fixture.Audit.FailPhase = null;
        var restarted = new ClientSecretRotationService(new EncryptedClientSecretStore(fixture.Configuration), fixture.Validator, fixture.Audit);
        var result = await restarted.GetMetadataAsync(CancellationToken.None);
        Assert.Equal(fixture.Revision(), result.Revision);
        Assert.Null(fixture.Store.ReadPending());
        Assert.Single(fixture.Audit.Phases, phase => phase == "success");
    }

    [Fact]
    public async Task Successful_audit_is_not_duplicated_if_journal_cleanup_was_interrupted()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-replacement");
        var payload = fixture.Store.Read();
        fixture.Store.WritePending(new PendingClientSecretRotation
        {
            Payload = payload,
            Operation = new ClientSecretOperation { Revision = payload.Revision, Key = ClientSecretKeys.AzureAd }
        });
        await fixture.Service.GetMetadataAsync(CancellationToken.None);
        Assert.Single(fixture.Audit.Phases, phase => phase == "success");
        Assert.Null(fixture.Store.ReadPending());
    }

    [Fact]
    public async Task Concurrent_updates_to_one_revision_allow_only_one_replacement()
    {
        using var fixture = new RotationFixture();
        var otherStore = new EncryptedClientSecretStore(fixture.Configuration);
        var other = new ClientSecretRotationService(otherStore, fixture.Validator, fixture.Audit);
        var initial = fixture.Revision();
        var updates = new[]
        {
            fixture.Service.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-one", DateTimeOffset.UtcNow.AddDays(60),
                initial, null, "console", null, CancellationToken.None),
            other.ReplaceAsync(ClientSecretKeys.PartnerCenter, "synthetic-two", DateTimeOffset.UtcNow.AddDays(60),
                initial, null, "console", null, CancellationToken.None)
        };
        var errors = new List<Exception>();
        foreach (var update in updates)
        {
            try { await update; } catch (Exception exception) { errors.Add(exception); }
        }
        Assert.Single(errors);
        Assert.Equal("CREDENTIAL_REVISION_CONFLICT", Assert.IsType<ClientSecretException>(errors[0]).Code);
        Assert.Single(fixture.Store.Read().Credentials);
    }

    [Fact]
    public async Task Both_credential_consumers_see_the_current_revision()
    {
        using var fixture = new RotationFixture();
        var first = fixture.Store.GetCurrent(ClientSecretKeys.AzureAd);
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-azure");
        Assert.NotEqual(first.Revision, fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Revision);
        await fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "synthetic-partner");
        Assert.Equal("synthetic-azure", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Equal("synthetic-partner", fixture.Store.GetCurrent(ClientSecretKeys.PartnerCenter).Value);
    }

    [Fact]
    public async Task Expiry_warning_starts_30_days_before_expiry_and_never_returns_values()
    {
        using var fixture = new RotationFixture();
        var expiry = DateTimeOffset.UtcNow.AddDays(31);
        await fixture.Service.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-secret", expiry,
            fixture.Revision(), null, "console", null, CancellationToken.None);
        var payload = fixture.Store.Read();
        var before = fixture.Store.Metadata(payload, expiry.AddDays(-30).AddSeconds(-1));
        var warning = fixture.Store.Metadata(payload, expiry.AddDays(-30));
        var expired = fixture.Store.Metadata(payload, expiry);
        Assert.False(before.Credentials[0].ExpiresSoon);
        Assert.True(warning.Credentials[0].ExpiresSoon);
        Assert.False(warning.Credentials[0].Expired);
        Assert.True(expired.Credentials[0].Expired);
        Assert.DoesNotContain("synthetic-secret", JsonSerializer.Serialize(warning));
    }

    [Fact]
    public async Task Expired_replacement_is_rejected_without_validation_or_activation()
    {
        using var fixture = new RotationFixture();
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.Service.ReplaceAsync(ClientSecretKeys.AzureAd,
            "synthetic-secret", DateTimeOffset.UtcNow.AddDays(-1), Guid.Empty, null, "console", null, CancellationToken.None));
        Assert.Equal(0, fixture.Validator.Calls);
        Assert.Equal(Guid.Empty, fixture.Store.Read().Revision);
    }

    [Fact]
    public async Task Clearing_one_override_preserves_the_other_and_changes_revision()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-azure");
        var previous = await fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "synthetic-partner");
        var result = await fixture.Service.ClearAsync(ClientSecretKeys.AzureAd, "Synthetic recovery test", CancellationToken.None);
        Assert.NotEqual(previous.Revision, result.Revision);
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Equal("synthetic-partner", fixture.Store.GetCurrent(ClientSecretKeys.PartnerCenter).Value);
    }

    [Fact]
    public async Task Break_glass_clear_all_recovers_corrupt_active_and_pending_store()
    {
        using var fixture = new RotationFixture();
        Directory.CreateDirectory(fixture.Root);
        File.WriteAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName), "corrupt-synthetic");
        File.WriteAllText(Path.Combine(fixture.Root, "client-secrets.pending.json"), "corrupt-synthetic");
        var result = await fixture.Service.ClearAsync("all", "Synthetic corrupt-store recovery", CancellationToken.None);
        Assert.NotEqual(Guid.Empty, result.Revision);
        Assert.Empty(fixture.Store.Read().Credentials);
        Assert.Null(fixture.Store.ReadPending());
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Contains("recovery_from_unreadable_store", fixture.Audit.Phases);
        Assert.Equal(["recovery_from_unreadable_store", "prepare", "success"], fixture.Audit.Phases);
    }

    [Fact]
    public async Task Recovery_still_requires_the_prepare_audit_when_current_store_is_corrupt()
    {
        using var fixture = new RotationFixture();
        Directory.CreateDirectory(fixture.Root);
        var path = Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName);
        File.WriteAllText(path, "corrupt-synthetic");
        fixture.Audit.FailPhase = "prepare";
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.Service.ClearAsync("all", "Synthetic recovery", CancellationToken.None));
        Assert.Equal("corrupt-synthetic", File.ReadAllText(path));
    }

    [Fact]
    public void Partial_storage_configuration_is_rejected()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = Path.GetTempPath()
        }).Build();
        Assert.Throws<ClientSecretException>(() => new EncryptedClientSecretStore(config));
    }

    public sealed record CustomerCase(string Name, string? Id, string? Secret, Dictionary<string, object?>? Saved,
        string? PreparedPartnerId, string Expected, string? Value);

    public static IEnumerable<object[]> CustomerCases()
    {
        var path = Path.Combine(FindProjectRoot(), "tests", "Platform.Tests", "customer-credential-cases.json");
        foreach (var item in JsonSerializer.Deserialize<CustomerCase[]>(File.ReadAllText(path), JsonSerializerOptions.Web)!)
            yield return [item];
    }

    [Theory]
    [MemberData(nameof(CustomerCases))]
    public void Shared_customer_credential_cases(CustomerCase item)
    {
        using var f = new RotationFixture();
        f.Configuration["AZURE_AD_CLIENT_ID"] = "00000000-0000-0000-0000-000000000001";
        f.Configuration["PARTNER_CENTER_CLIENT_ID"] = "00000000-0000-0000-0000-000000000002";
        f.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = item.Id;
        f.Configuration[ClientSecretKeys.Customer] = item.Secret;
        var now = DateTimeOffset.UtcNow;
        if (item.Saved != null)
        {
            item.Saved["changedAt"] = item.Saved["expiresAt"] = now;
            var credentials = new Dictionary<string, object> { [ClientSecretKeys.Customer] = item.Saved };
            Write(EncryptedClientSecretStore.CustomerFile, "styrimp-customer-app:v1"u8,
                new { revision = Guid.NewGuid(), updatedAt = now, credentials });
        }
        if (item.PreparedPartnerId != null)
        {
            var prepared = new { clientId = item.PreparedPartnerId, value = "synthetic-partner", expiresAt = now };
            var apps = new { PARTNER_CENTER_CLIENT_SECRET = new { prepared, preparedAt = now, generation = Guid.Empty } };
            Write(EncryptedClientSecretStore.AppFile, "styrimp-app-replacements:v1"u8, new { revision = Guid.NewGuid(), apps });
        }
        if (item.Expected is "unreadable" or "disabled")
        {
            var error = Assert.Throws<ClientSecretException>(() => f.Store.GetCurrent(ClientSecretKeys.Customer));
            Assert.Equal(item.Expected == "disabled" ? "CREDENTIAL_NOT_CONFIGURED" : "CREDENTIAL_STORE_UNREADABLE", error.Code);
            return;
        }
        var result = f.Store.GetCurrent(ClientSecretKeys.Customer);
        Assert.Equal((item.Expected, item.Value), (result.ClientId, result.Value));

        // Encrypt raw JSON so malformed fields reach the reader without model conversion.
        void Write(string file, ReadOnlySpan<byte> purpose, object data)
        {
            Directory.CreateDirectory(f.Root);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
            var ciphertext = new byte[bytes.Length];
            using var aes = new AesGcm(Convert.FromBase64String(f.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]!), tag.Length);
            aes.Encrypt(nonce, bytes, ciphertext, tag, purpose);
            File.WriteAllText(Path.Combine(f.Root, file), JsonSerializer.Serialize(new { version = 1, nonce, tag, ciphertext }));
        }
    }

    [Fact]
    public async Task Dotnet_fixture_is_available_for_cross_runtime_verification()
    {
        var projectRoot = FindProjectRoot();
        var target = Path.Combine(projectRoot, ".data", "credential-checks");
        Directory.CreateDirectory(target);
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = target,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = key
        }).Build();
        var store = new EncryptedClientSecretStore(config);
        await using var lease = await store.AcquireLockAsync(CancellationToken.None);
        store.Publish(new ClientSecretPayload
        {
            Revision = Guid.Parse("00000000-0000-0000-0000-000000000003"), UpdatedAt = DateTimeOffset.UtcNow,
            Credentials = new()
            {
                [ClientSecretKeys.AzureAd] = new()
                {
                    Value = "dotnet-synthetic-secret", ExpiresAt = DateTimeOffset.UtcNow.AddDays(60),
                    ChangedAt = DateTimeOffset.UtcNow
                }
            }
        });
        store.Publish(new ClientSecretPayload
        {
            Revision = Guid.NewGuid(), UpdatedAt = DateTimeOffset.UtcNow,
            Credentials = new()
            {
                [ClientSecretKeys.Customer] = new()
                {
                    ClientId = Guid.Parse("00000000-0000-0000-0000-000000000005"),
                    Value = "dotnet-customer", ExpiresAt = DateTimeOffset.UtcNow.AddDays(60),
                    ChangedAt = DateTimeOffset.UtcNow
                }
            }
        }, true);
        File.Copy(Path.Combine(target, EncryptedClientSecretStore.FileName), Path.Combine(target, "dotnet-envelope.json"), overwrite: true);
        File.WriteAllText(Path.Combine(target, "dotnet-key.txt"), key);
        Assert.Equal("dotnet-synthetic-secret", store.GetCurrent(ClientSecretKeys.AzureAd).Value);
    }

    private static string FindProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Platform.sln")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("Test checkout was not found.");
    }
}

internal sealed class RotationFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"styrimp-credentials-{Guid.NewGuid():N}");
    public IConfiguration Configuration { get; }
    public EncryptedClientSecretStore Store { get; }
    public FakeSecretValidator Validator { get; } = new();
    public FakeRotationAudit Audit { get; } = new();
    public ClientSecretRotationService Service { get; }

    public RotationFixture()
    {
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = Root,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["AZURE_AD_CLIENT_SECRET"] = "bootstrap-sign-in",
            ["PARTNER_CENTER_CLIENT_SECRET"] = "bootstrap-partner"
        }).Build();
        Store = new EncryptedClientSecretStore(Configuration);
        Service = new ClientSecretRotationService(Store, Validator, Audit);
    }

    public Guid Revision(bool customer = false) => Store.EditRevision(Store.Read(customer), customer);

    public Task<ClientSecretsMetadata> ReplaceAsync(string key, string value) => Service.ReplaceAsync(key, value,
        DateTimeOffset.UtcNow.AddDays(60), Revision(), null, "console", null, CancellationToken.None);

    public void Dispose()
    {
        if (Directory.Exists(Root)) { Directory.Delete(Root, recursive: true); }
    }
}

internal sealed class FakeSecretValidator : IClientSecretValidator
{
    public string? LastValidated { get; private set; }
    public bool Reject { get; set; }
    public int Calls { get; private set; }
    public DateTimeOffset? SeenDuring { get; private set; }
    public async Task ValidateAsync(string key, string value, CancellationToken cancellationToken, Guid? clientId = null)
    {
        LastValidated = value;
        Calls++;
        await Task.Delay(5, cancellationToken);
        SeenDuring = DateTimeOffset.UtcNow;
        if (Reject)
        {
            throw new ClientSecretException("CREDENTIAL_VALIDATION_FAILED", "Synthetic provider rejection.", 400);
        }
    }
}

internal sealed class FakeRotationAudit : IClientSecretRotationAudit
{
    private readonly List<(Guid Revision, string Phase)> _records = [];
    public List<ClientSecretOperation> Operations { get; } = [];
    public string? FailPhase { get; set; }
    public IReadOnlyList<string> Phases => _records.Select(record => record.Phase).ToArray();

    public Task WriteAsync(ClientSecretOperation operation, string phase, CancellationToken cancellationToken)
    {
        if (phase == FailPhase) { throw new InvalidOperationException("Synthetic unavailable audit database."); }
        _records.Add((operation.Revision, phase));
        Operations.Add(operation);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(Guid revision, string phase, CancellationToken cancellationToken) =>
        Task.FromResult(_records.Contains((revision, phase)));
}
