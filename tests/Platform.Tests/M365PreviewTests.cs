using Platform.Core.Modules.M365;

namespace Platform.Tests;

public sealed class M365PreviewTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:x12}");

    private static readonly Guid CustomerA = Id(0xa1), CustomerB = Id(0xa2);
    private const string TenantA = "00000000-0000-0000-0000-0000000000b1", TenantB = "00000000-0000-0000-0000-0000000000b2";
    private static readonly Guid SkuE3 = Id(0x5e3), SkuF3 = Id(0x5f3), Ada = Id(1), Bo = Id(2), Cy = Id(3), Dee = Id(4);
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static M365Sku Sku(int? enabled = 25, int? consumed = 22, string? status = "Enabled", int? warning = 0, int? suspended = 0, Guid? id = null) =>
        new(id ?? SkuE3, "SPE_E3", "Microsoft 365 E3", status, enabled, warning, suspended, consumed);

    private static FakeM365Provider Tenant(string tenant = TenantA, params string[] domains)
    {
        var provider = new FakeM365Provider().AddTenant(tenant, domains.Length == 0 ? ["example.test"] : domains);
        return provider.AddSku(tenant, Sku()).AddUser(tenant, new FakeUser(Ada, "ada@example.test"));
    }

    private static M365PreviewService Service(IM365Provider provider, DateTimeOffset? now = null) => new(provider, new Clock(now ?? T0));

    private static M365PreviewRequest Assign(string address = "ada@example.test", Guid? sku = null, Guid? customer = null, string tenant = TenantA) =>
        new(customer ?? CustomerA, tenant, "assign_license", address, sku ?? SkuE3);

    private static M365PreviewRequest Disable(string address = "ada@example.test", Guid? requester = null, Guid[]? admins = null) =>
        new(CustomerA, TenantA, "disable_user", address, RequesterObjectId: requester ?? Bo, ApprovedAdminObjectIds: admins ?? [Cy, Dee]);

    private static M365PreviewRequest Create(string address = "new.person@example.test") => new(CustomerA, TenantA, "create_user", address);

    private static Task<M365PreviewSnapshot> Preview(IM365Provider provider, M365PreviewRequest request, DateTimeOffset? now = null) =>
        Service(provider, now).PreviewAsync(request, Token);

    private static void Refused(M365PreviewSnapshot snapshot, params string[] codes)
    {
        Assert.False(snapshot.Allowed);
        Assert.Null(snapshot.Impact);
        Assert.Equal(codes, snapshot.Refusals.Select(r => r.Code).ToArray());
        Assert.All(snapshot.Refusals, r => Assert.False(string.IsNullOrWhiteSpace(r.Message)));
    }

    // ---- assign_license

    [Fact]
    public async Task Assigning_an_available_license_is_allowed_and_says_what_changes()
    {
        var snapshot = await Preview(Tenant(), Assign());
        Assert.True(snapshot.Allowed);
        Assert.Empty(snapshot.Refusals);
        Assert.Equal("Assigns one Microsoft 365 E3 seat to ada@example.test. 3 of 25 seats free before, 2 after. Nothing is bought.", snapshot.Impact);
        Assert.Equal("3", snapshot.Facts["seats_free"]);
        Assert.Equal(T0, snapshot.ReadAt);
    }

    [Fact]
    public async Task The_license_label_falls_back_to_the_part_number()
    {
        var provider = Tenant().AddSku(TenantA, Sku(id: SkuF3) with { DisplayName = null, PartNumber = "SPE_F3" });
        Assert.Contains("one SPE_F3 seat", (await Preview(provider, Assign(sku: SkuF3))).Impact);
    }

    [Fact]
    public async Task The_last_free_seat_may_be_assigned()
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(10, 9))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        Assert.Equal("Assigns one Microsoft 365 E3 seat to ada@example.test. 1 of 10 seats free before, 0 after. Nothing is bought.",
            (await Preview(provider, Assign())).Impact);
    }

    [Theory]
    [InlineData(25, 25)]
    [InlineData(25, 26)]
    [InlineData(0, 0)]
    public async Task Without_a_free_seat_nothing_is_assigned(int enabled, int consumed)
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(enabled, consumed))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        var snapshot = await Preview(provider, Assign());
        Refused(snapshot, "no_free_seat");
        Assert.Equal("0", snapshot.Facts["seats_free"]);
        Assert.Contains("never buys", snapshot.Refusals[0].Message);
    }

    [Fact]
    public async Task Warning_and_suspended_units_never_count_as_free()
    {
        var full = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(25, 25, warning: 40, suspended: 40))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        Refused(await Preview(full, Assign()), "no_free_seat");

        var quiet = await Preview(Tenant(), Assign());
        var noisy = await Preview(new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(warning: 99, suspended: 99))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test")), Assign());
        Assert.Equal(quiet.Impact, noisy.Impact);
        Assert.Equal(quiet.Hash, noisy.Hash);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(25, null)]
    [InlineData(null, null)]
    [InlineData(-1, 3)]
    [InlineData(25, -1)]
    public async Task Unusable_seat_counts_refuse_as_unknown(int? enabled, int? consumed)
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(enabled, consumed))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        Refused(await Preview(provider, Assign()), "seats_unknown");
    }

    [Fact]
    public async Task An_unreadable_license_list_refuses_as_unknown()
    {
        var provider = Tenant().ScriptUnknown(TenantA, FakeOperation.Skus);
        Refused(await Preview(provider, Assign()), "seats_unknown");
    }

    [Theory]
    [InlineData("Warning")]
    [InlineData("Suspended")]
    [InlineData("Deleted")]
    [InlineData("LockedOut")]
    public async Task A_license_that_is_not_enabled_is_refused(string status)
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(status: status))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        var snapshot = await Preview(provider, Assign());
        Refused(snapshot, "sku_not_enabled");
        Assert.Contains(status, snapshot.Refusals[0].Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_license_without_a_status_refuses_as_unknown(string? status)
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(status: status))
            .AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        Refused(await Preview(provider, Assign()), "sku_status_unknown");
    }

    [Fact]
    public async Task The_chosen_license_must_exist_exactly_once()
    {
        Refused(await Preview(Tenant(), Assign(sku: SkuF3)), "sku_not_found");
        Refused(await Preview(Tenant().AddSku(TenantA, Sku()), Assign()), "sku_ambiguous");
        var none = await Preview(Tenant(), new M365PreviewRequest(CustomerA, TenantA, "assign_license", "ada@example.test"));
        Refused(none, "sku_not_chosen");
        Refused(await Preview(Tenant(), Assign(sku: Guid.Empty)), "sku_not_chosen");
    }

    [Fact]
    public async Task An_unknown_user_is_refused_and_the_license_is_still_checked()
    {
        var snapshot = await Preview(Tenant(), Assign("nobody@example.test"));
        Refused(snapshot, "user_not_found");
        Assert.Equal("3", snapshot.Facts["seats_free"]);
    }

    [Fact]
    public async Task A_disabled_user_is_refused()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = false });
        Refused(await Preview(provider, Assign("bo@example.test")), "account_disabled");
    }

    [Fact]
    public async Task An_unknown_account_state_is_refused_with_its_own_reason()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = null });
        Refused(await Preview(provider, Assign("bo@example.test")), "account_state_unknown");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("USA")]
    [InlineData("1A")]
    [InlineData("é1")]
    public async Task A_user_needs_a_two_letter_usage_location(string? location)
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { UsageLocation = location });
        var snapshot = await Preview(provider, Assign("bo@example.test"));
        Refused(snapshot, "usage_location_missing");
        Assert.Contains("usage location", snapshot.Refusals[0].Message);
    }

    [Fact]
    public async Task A_direct_assignment_of_the_same_license_is_refused()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test")
        {
            Assignments = [new(SkuE3, null, "Active", null)]
        });
        Refused(await Preview(provider, Assign("bo@example.test")), "already_assigned");
    }

    [Fact]
    public async Task A_direct_assignment_in_an_error_state_still_counts()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test")
        {
            Assignments = [new(SkuE3, null, "Error", "CountViolation")]
        });
        Refused(await Preview(provider, Assign("bo@example.test")), "already_assigned");
    }

    [Fact]
    public async Task A_license_that_comes_from_a_group_is_refused_until_the_owner_decides()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test")
        {
            Assignments = [new(SkuE3, Id(0x99), "Active", null)]
        });
        Refused(await Preview(provider, Assign("bo@example.test")), "assigned_by_group");
    }

    [Fact]
    public async Task Other_licenses_of_the_user_do_not_block_the_assignment()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test")
        {
            Assignments = [new(SkuF3, null, "Active", null), new(SkuF3, Id(0x99), "Active", null)]
        });
        Assert.True((await Preview(provider, Assign("bo@example.test"))).Allowed);
    }

    [Fact]
    public async Task An_unreadable_assignment_list_refuses_as_unknown()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Assignments = null });
        Refused(await Preview(provider, Assign("bo@example.test")), "assignments_unknown");
    }

    [Fact]
    public async Task Every_reason_is_reported_together_in_a_fixed_order()
    {
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(5, 5, "Suspended"))
            .AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = false, UsageLocation = null, Assignments = [new(SkuE3, null, "Active", null)] });
        Refused(await Preview(provider, Assign("bo@example.test")),
            "account_disabled", "usage_location_missing", "already_assigned", "sku_not_enabled", "no_free_seat");
    }

    [Fact]
    public async Task A_user_that_is_not_visible_yet_is_refused_and_found_on_the_next_preview()
    {
        // 404 after creation: the lookup does not see the new user until a later read.
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test"), visibleAfterReads: 1);
        var first = await Preview(provider, Assign("bo@example.test"));
        Refused(first, "user_not_found");
        var second = await Preview(provider, Assign("bo@example.test"));
        Assert.True(second.Allowed);
        Assert.True(M365PreviewSnapshot.Compare(first, second, T0).DiffersMaterially);
    }

    // ---- disable_user

    [Fact]
    public async Task Disabling_an_ordinary_cloud_user_is_allowed_and_says_what_changes()
    {
        var snapshot = await Preview(Tenant(), Disable());
        Assert.True(snapshot.Allowed);
        Assert.Equal("ada@example.test cannot sign in afterwards. Open sessions end within minutes, at most about an hour. Mailbox, files and licenses stay. Undo: unblock.", snapshot.Impact);
    }

    [Fact]
    public async Task A_user_with_a_directory_role_is_never_disabled()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Roles = ["Helpdesk Administrator"] });
        Refused(await Preview(provider, Disable("bo@example.test", requester: Ada)), "has_directory_role");
    }

    [Fact]
    public async Task A_member_of_a_role_assignable_group_is_never_disabled()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Groups = ["Role holders"] });
        Refused(await Preview(provider, Disable("bo@example.test", requester: Ada)), "in_role_assignable_group");
    }

    [Fact]
    public async Task A_user_synced_from_on_premises_is_never_disabled()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Synced = true });
        Refused(await Preview(provider, Disable("bo@example.test", requester: Ada)), "synced_from_onprem");
    }

    [Fact]
    public async Task The_requester_cannot_disable_themselves()
    {
        var snapshot = await Preview(Tenant(), Disable(requester: Ada));
        Refused(snapshot, "requester_is_target");
    }

    [Fact]
    public async Task An_unknown_requester_refuses()
    {
        var request = Disable() with { RequesterObjectId = null };
        Refused(await Preview(Tenant(), request), "requester_unknown");
    }

    [Fact]
    public async Task The_last_approved_administrator_is_never_disabled()
    {
        Refused(await Preview(Tenant(), Disable(admins: [Ada])), "last_administrator");
        Refused(await Preview(Tenant(), Disable(admins: [Ada, Ada])), "last_administrator");
    }

    [Fact]
    public async Task One_of_several_or_none_of_the_administrators_may_be_disabled()
    {
        Assert.True((await Preview(Tenant(), Disable(admins: [Ada, Cy]))).Allowed);
        Assert.True((await Preview(Tenant(), Disable(admins: [Cy]))).Allowed);
        Assert.True((await Preview(Tenant(), Disable(admins: []))).Allowed);
    }

    [Fact]
    public async Task An_unknown_administrator_list_refuses()
    {
        var request = Disable() with { ApprovedAdminObjectIds = null };
        Refused(await Preview(Tenant(), request), "admins_unknown");
    }

    [Fact]
    public async Task A_user_that_is_already_blocked_is_refused()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = false });
        Refused(await Preview(provider, Disable("bo@example.test", requester: Ada)), "already_disabled");
    }

    [Fact]
    public async Task Unknown_account_data_refuses_each_with_its_own_reason()
    {
        var provider = Tenant()
            .AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = null })
            .AddUser(TenantA, new FakeUser(Cy, "cy@example.test") { Synced = null })
            .AddUser(TenantA, new FakeUser(Dee, "dee@example.test") { Roles = null, Groups = null });
        Refused(await Preview(provider, Disable("bo@example.test", requester: Ada)), "account_state_unknown");
        Refused(await Preview(provider, Disable("cy@example.test", requester: Ada)), "sync_state_unknown");
        Refused(await Preview(provider, Disable("dee@example.test", requester: Ada)), "roles_unknown", "groups_unknown");
    }

    [Fact]
    public async Task A_user_that_does_not_exist_cannot_be_disabled()
    {
        var provider = Tenant();
        Refused(await Preview(provider, Disable("nobody@example.test")), "user_not_found");
        Assert.DoesNotContain(provider.Calls, c => c.Operation is FakeOperation.Roles or FakeOperation.Groups);
    }

    // ---- create_user

    [Fact]
    public async Task Creating_a_user_on_a_verified_domain_is_allowed_and_says_what_changes()
    {
        var snapshot = await Preview(Tenant(), Create());
        Assert.True(snapshot.Allowed);
        Assert.Equal("Creates new.person@example.test without a license. The account can sign in after the password handover.", snapshot.Impact);
    }

    [Fact]
    public async Task The_domain_is_compared_without_regard_to_case()
    {
        Assert.True((await Preview(Tenant(TenantA, "Example.Test"), Create("New.Person@EXAMPLE.test"))).Allowed);
    }

    [Fact]
    public async Task An_unverified_domain_is_refused()
    {
        var snapshot = await Preview(Tenant(), Create("new.person@other.test"));
        Refused(snapshot, "domain_not_verified");
        Assert.Contains("other.test", snapshot.Refusals[0].Message);
    }

    [Fact]
    public async Task An_address_in_use_is_refused()
    {
        Refused(await Preview(Tenant(), Create("ada@example.test")), "address_in_use");
        Refused(await Preview(Tenant(), Create("ADA@example.test")), "address_in_use");
    }

    [Fact]
    public async Task A_duplicate_that_appears_after_the_preview_is_caught_by_the_next_one()
    {
        var provider = Tenant().ScriptDuplicateAddress(TenantA, "new.person@example.test", Dee, appearsAfterReads: 1);
        var first = await Preview(provider, Create());
        var second = await Preview(provider, Create());
        Assert.True(first.Allowed);
        Refused(second, "address_in_use");
        var comparison = M365PreviewSnapshot.Compare(first, second, T0);
        Assert.True(comparison.DiffersMaterially);
        Assert.False(comparison.SafeToRun);
    }

    [Theory]
    [InlineData("admin@example.test")]
    [InlineData("Postmaster@example.test")]
    [InlineData("root@example.test")]
    public async Task A_reserved_name_is_refused(string address) =>
        Refused(await Preview(Tenant(), Create(address)), "address_reserved");

    [Fact]
    public async Task An_unreadable_domain_list_refuses_as_unknown()
    {
        var provider = Tenant().ScriptUnknown(TenantA, FakeOperation.Domains);
        Refused(await Preview(provider, Create()), "domains_unknown");
    }

    [Fact]
    public async Task Reasons_of_a_creation_come_in_a_fixed_order()
    {
        Refused(await Preview(Tenant(), Create("admin@other.test")), "address_reserved", "domain_not_verified");
    }

    // ---- invalid requests

    [Theory]
    [InlineData("")]
    [InlineData("not an address")]
    [InlineData("ada@example.test\n")]
    [InlineData("ada@localhost")]
    public async Task An_invalid_address_refuses_every_kind_without_reading(string address)
    {
        var provider = Tenant();
        foreach (var kind in new[] { "assign_license", "disable_user", "create_user" })
            Refused(await Preview(provider, new M365PreviewRequest(CustomerA, TenantA, kind, address, SkuE3, Bo, [Cy])), "address_invalid");
        Assert.Empty(provider.Calls);
    }

    [Theory]
    [InlineData("remove_license")]
    [InlineData("enable_user")]
    [InlineData("add_group_member")]
    [InlineData("")]
    public async Task Other_kinds_are_not_previewed(string kind)
    {
        var provider = Tenant();
        Refused(await Preview(provider, new M365PreviewRequest(CustomerA, TenantA, kind, "ada@example.test", SkuE3)), "kind_not_supported");
        Assert.Empty(provider.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("contoso")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task An_unusable_tenant_refuses_without_reading(string tenant)
    {
        var provider = Tenant();
        Refused(await Preview(provider, Assign(tenant: tenant)), "tenant_invalid");
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task An_empty_customer_refuses_without_reading()
    {
        var provider = Tenant();
        Refused(await Preview(provider, Assign(customer: Guid.Empty)), "customer_invalid");
        Assert.Empty(provider.Calls);
    }

    // ---- provider faults

    [Theory]
    [InlineData(M365FaultKind.Timeout, "provider_timeout", "did not answer in time")]
    [InlineData(M365FaultKind.Forbidden, "provider_forbidden", "GDAP")]
    [InlineData(M365FaultKind.ConsentMissing, "consent_missing", "has not approved the STYRIMP Microsoft 365 app")]
    public async Task A_provider_fault_refuses_with_its_own_reason_and_stops_reading(M365FaultKind kind, string code, string text)
    {
        var provider = Tenant().ScriptFault(TenantA, kind);
        var snapshot = await Preview(provider, Assign());
        Refused(snapshot, code);
        Assert.Contains(text, snapshot.Refusals[0].Message);
        Assert.Single(provider.Calls);
        Assert.Empty(snapshot.Facts);
        Assert.DoesNotContain("Exception", snapshot.Refusals[0].Message);
    }

    [Theory]
    [InlineData(120, "in about 2 minutes")]
    [InlineData(30, "in about 30 seconds")]
    [InlineData(0, "in a few seconds")]
    public async Task A_throttled_read_says_how_long_to_wait(int seconds, string phrase)
    {
        var provider = Tenant().ScriptTooManyRequests(TenantA, TimeSpan.FromSeconds(seconds));
        var snapshot = await Preview(provider, Assign());
        Refused(snapshot, "provider_throttled");
        Assert.Contains(phrase, snapshot.Refusals[0].Message);
    }

    [Fact]
    public async Task A_throttled_read_without_a_wait_uses_the_default()
    {
        var provider = Tenant().ScriptFault(TenantA, M365FaultKind.Throttled);
        Assert.Contains("in about a minute", (await Preview(provider, Assign())).Refusals[0].Message);
    }

    [Theory]
    [InlineData(FakeOperation.UserState)]
    [InlineData(FakeOperation.Assignments)]
    [InlineData(FakeOperation.Skus)]
    public async Task A_fault_in_a_later_read_stops_the_preview_there(FakeOperation failing)
    {
        var provider = Tenant().ScriptTimeout(TenantA, failing);
        var snapshot = await Preview(provider, Assign());
        Refused(snapshot, "provider_timeout");
        Assert.Equal(failing, provider.Calls[^1].Operation);
    }

    [Theory]
    [InlineData(FakeOperation.Roles)]
    [InlineData(FakeOperation.Groups)]
    public async Task A_fault_while_looking_for_privileges_refuses_the_disable(FakeOperation failing)
    {
        var provider = Tenant().ScriptForbidden(TenantA, failing);
        var snapshot = await Preview(provider, Disable());
        Refused(snapshot, "provider_forbidden");
        Assert.Equal(failing, provider.Calls[^1].Operation);
    }

    [Fact]
    public async Task A_fault_is_used_up_and_the_next_preview_works()
    {
        var provider = Tenant().ScriptTimeout(TenantA);
        Refused(await Preview(provider, Assign()), "provider_timeout");
        Assert.True((await Preview(provider, Assign())).Allowed);
    }

    [Fact]
    public async Task A_failed_domain_read_refuses_a_creation()
    {
        Refused(await Preview(Tenant().ScriptMissingConsent(TenantA, FakeOperation.Domains), Create()), "consent_missing");
    }

    [Fact]
    public async Task Cancellation_is_not_turned_into_a_refusal()
    {
        using var cancel = new CancellationTokenSource();
        var provider = new CancellingProvider(cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(provider).PreviewAsync(Assign(), cancel.Token));
    }

    private sealed class CancellingProvider(CancellationTokenSource source) : IM365Provider
    {
        private Task<T> Cancel<T>()
        {
            source.Cancel();
            return Task.FromCanceled<T>(source.Token);
        }

        public Task<M365Read<Guid?>> FindUserAsync(string tenantId, string address, CancellationToken cancellationToken) => Cancel<M365Read<Guid?>>();
        public Task<M365Read<M365UserState>> GetUserStateAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => Cancel<M365Read<M365UserState>>();
        public Task<M365Read<IReadOnlyList<string>?>> GetDirectRolesAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => Cancel<M365Read<IReadOnlyList<string>?>>();
        public Task<M365Read<IReadOnlyList<string>?>> GetRoleAssignableGroupsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => Cancel<M365Read<IReadOnlyList<string>?>>();
        public Task<M365Read<IReadOnlyList<M365Sku>?>> GetSkusAsync(string tenantId, CancellationToken cancellationToken) => Cancel<M365Read<IReadOnlyList<M365Sku>?>>();
        public Task<M365Read<IReadOnlyList<M365LicenseAssignment>?>> GetLicenseAssignmentsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => Cancel<M365Read<IReadOnlyList<M365LicenseAssignment>?>>();
        public Task<M365Read<IReadOnlyList<string>?>> GetVerifiedDomainsAsync(string tenantId, CancellationToken cancellationToken) => Cancel<M365Read<IReadOnlyList<string>?>>();
    }

    // ---- tenant isolation

    private static FakeM365Provider TwoCustomers() =>
        new FakeM365Provider()
            .AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(25, 22)).AddUser(TenantA, new FakeUser(Ada, "ada@example.test"))
            .AddUser(TenantA, new FakeUser(Bo, "only.in.a@example.test"))
            .AddTenant(TenantB, "other.test", "example.test").AddSku(TenantB, Sku(10, 4)).AddUser(TenantB, new FakeUser(Cy, "ada@example.test"));

    [Fact]
    public async Task A_preview_only_uses_data_of_its_own_tenant()
    {
        var provider = TwoCustomers();
        var a = await Preview(provider, Assign());
        var b = await Preview(provider, Assign(customer: CustomerB, tenant: TenantB));
        Assert.Equal(Ada.ToString("D"), a.Facts["user_id"]);
        Assert.Equal(Cy.ToString("D"), b.Facts["user_id"]);
        Assert.Equal("3", a.Facts["seats_free"]);
        Assert.Equal("6", b.Facts["seats_free"]);
        Assert.Contains("6 of 10 seats", b.Impact);
        Assert.NotEqual(a.Hash, b.Hash);
        Assert.Equal(TenantA, a.TenantId);
        Assert.Equal(TenantB, b.TenantId);
        Assert.Equal(CustomerB, b.CustomerId);
        // Each read named the tenant of its own preview, nothing else.
        Assert.Equal([TenantA], provider.Calls.Take(4).Select(c => c.TenantId).Distinct().ToArray());
        Assert.Equal([TenantB], provider.Calls.Skip(4).Select(c => c.TenantId).Distinct().ToArray());
    }

    [Fact]
    public async Task A_user_of_another_customer_is_not_found()
    {
        var provider = TwoCustomers();
        var snapshot = await Preview(provider, Assign("only.in.a@example.test", customer: CustomerB, tenant: TenantB));
        Refused(snapshot, "user_not_found");
        Assert.DoesNotContain("user_id", snapshot.Facts.Keys);
        Assert.All(provider.Calls, c => Assert.Equal(TenantB, c.TenantId));
    }

    [Fact]
    public async Task A_license_of_another_customer_is_not_found()
    {
        var provider = TwoCustomers().AddSku(TenantA, Sku(id: SkuF3));
        Refused(await Preview(provider, Assign(sku: SkuF3, customer: CustomerB, tenant: TenantB)), "sku_not_found");
    }

    [Fact]
    public async Task Domains_of_another_customer_do_not_verify_an_address()
    {
        var provider = TwoCustomers();
        Refused(await Preview(provider, new M365PreviewRequest(CustomerB, TenantB, "create_user", "new.person@third.test")), "domain_not_verified");
        Assert.True((await Preview(provider, new M365PreviewRequest(CustomerB, TenantB, "create_user", "new.person@other.test"))).Allowed);
        Refused(await Preview(provider, Create("new.person@other.test")), "domain_not_verified");
    }

    [Fact]
    public async Task An_answer_from_another_tenant_is_never_used()
    {
        var provider = TwoCustomers().ScriptAnswersFrom(TenantB, TenantA);
        var snapshot = await Preview(provider, Assign(customer: CustomerB, tenant: TenantB));
        Refused(snapshot, "tenant_mismatch");
        Assert.Empty(snapshot.Facts);
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async Task A_later_answer_from_another_tenant_also_stops_the_preview()
    {
        // The first read is fine; the provider then mixes up tenants.
        var provider = new MixingProvider(TwoCustomers());
        var snapshot = await Preview(provider, Disable());
        Refused(snapshot, "tenant_mismatch");
        Assert.DoesNotContain("roles", snapshot.Facts.Keys);
    }

    private sealed class MixingProvider(FakeM365Provider inner) : IM365Provider
    {
        public Task<M365Read<Guid?>> FindUserAsync(string tenantId, string address, CancellationToken cancellationToken) => inner.FindUserAsync(tenantId, address, cancellationToken);

        public async Task<M365Read<M365UserState>> GetUserStateAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
            (await inner.GetUserStateAsync(tenantId, userId, cancellationToken)) with { TenantId = TenantB };

        public Task<M365Read<IReadOnlyList<string>?>> GetDirectRolesAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => inner.GetDirectRolesAsync(tenantId, userId, cancellationToken);
        public Task<M365Read<IReadOnlyList<string>?>> GetRoleAssignableGroupsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => inner.GetRoleAssignableGroupsAsync(tenantId, userId, cancellationToken);
        public Task<M365Read<IReadOnlyList<M365Sku>?>> GetSkusAsync(string tenantId, CancellationToken cancellationToken) => inner.GetSkusAsync(tenantId, cancellationToken);
        public Task<M365Read<IReadOnlyList<M365LicenseAssignment>?>> GetLicenseAssignmentsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) => inner.GetLicenseAssignmentsAsync(tenantId, userId, cancellationToken);
        public Task<M365Read<IReadOnlyList<string>?>> GetVerifiedDomainsAsync(string tenantId, CancellationToken cancellationToken) => inner.GetVerifiedDomainsAsync(tenantId, cancellationToken);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-0000000000B1")]
    [InlineData("{00000000-0000-0000-0000-0000000000b1}")]
    [InlineData(" 00000000-0000-0000-0000-0000000000b1 ")]
    public async Task The_tenant_is_normalised_before_it_reaches_the_provider(string tenant)
    {
        var provider = Tenant();
        var snapshot = await Preview(provider, Assign(tenant: tenant));
        Assert.True(snapshot.Allowed);
        Assert.Equal(TenantA, snapshot.TenantId);
        Assert.All(provider.Calls, c => Assert.Equal(TenantA, c.TenantId));
    }

    [Fact]
    public async Task One_service_keeps_no_data_between_customers()
    {
        var provider = TwoCustomers();
        var service = Service(provider);
        await service.PreviewAsync(Assign(), Token);
        // Tenant B has no license with the id of tenant A's data and no such user: a cache would answer from A.
        var provider2 = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku()).AddUser(TenantA, new FakeUser(Ada, "ada@example.test"))
            .AddTenant(TenantB, "example.test");
        var shared = Service(provider2);
        Assert.True((await shared.PreviewAsync(Assign(), Token)).Allowed);
        var b = await shared.PreviewAsync(Assign(customer: CustomerB, tenant: TenantB), Token);
        Refused(b, "user_not_found", "sku_not_found");
    }

    [Fact]
    public async Task Previews_of_two_customers_never_compare_as_the_same()
    {
        var provider = TwoCustomers();
        var a = await Preview(provider, Assign());
        var b = await Preview(provider, Assign(customer: CustomerB, tenant: TenantB));
        Assert.True(M365PreviewSnapshot.Compare(a, b, T0).DiffersMaterially);
        // Same tenant, other customer record: still not the same change.
        var other = await Preview(provider, Assign(customer: CustomerB));
        Assert.NotEqual(a.Hash, other.Hash);
    }

    // ---- snapshot and hash

    [Fact]
    public async Task The_hash_is_deterministic_and_ignores_the_read_time()
    {
        var a = await Preview(Tenant(), Assign(), T0);
        var b = await Preview(Tenant(), Assign(), T0.AddHours(5));
        Assert.Equal(a.Hash, b.Hash);
        Assert.Matches("^[0-9a-f]{64}$", a.Hash);
        Assert.NotEqual(a.ReadAt, b.ReadAt);
        Assert.Equal(a.Facts.Keys.Order(StringComparer.Ordinal), a.Facts.Keys);
    }

    [Fact]
    public async Task The_hash_ignores_address_case_and_the_order_of_roles()
    {
        var one = await Preview(Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Roles = ["B role", "A role"] }), Disable("bo@example.test", requester: Ada));
        var two = await Preview(Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { Roles = ["A role", "B role"] }), Disable("BO@example.test", requester: Ada));
        Assert.Equal(one.Hash, two.Hash);
        Assert.True(one.IsIntact);
    }

    [Fact]
    public async Task The_hash_changes_with_anything_the_decision_rests_on()
    {
        var baseline = (await Preview(Tenant(), Assign())).Hash;
        var seats = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(25, 23)).AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        var location = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku()).AddUser(TenantA, new FakeUser(Ada, "ada@example.test") { UsageLocation = "DE" });
        var replaced = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku()).AddUser(TenantA, new FakeUser(Bo, "ada@example.test"));
        Assert.NotEqual(baseline, (await Preview(seats, Assign())).Hash);
        Assert.NotEqual(baseline, (await Preview(location, Assign())).Hash);
        Assert.NotEqual(baseline, (await Preview(replaced, Assign())).Hash);
        Assert.NotEqual(baseline, (await Preview(Tenant(), Assign("other@example.test"))).Hash);
    }

    [Fact]
    public async Task A_refused_and_an_allowed_preview_have_different_hashes()
    {
        var allowed = await Preview(Tenant(), Assign());
        var refused = await Preview(Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = false }), Assign("bo@example.test"));
        Assert.NotEqual(allowed.Hash, refused.Hash);
    }

    [Fact]
    public async Task The_wait_that_microsoft_asked_for_is_not_part_of_the_hash()
    {
        var one = await Preview(Tenant().ScriptTooManyRequests(TenantA, TimeSpan.FromSeconds(30)), Assign());
        var two = await Preview(Tenant().ScriptTooManyRequests(TenantA, TimeSpan.FromSeconds(300)), Assign());
        Assert.NotEqual(one.Refusals[0].Message, two.Refusals[0].Message);
        Assert.Equal(one.Hash, two.Hash);
    }

    // ---- comparison

    [Fact]
    public async Task A_fresh_identical_preview_is_safe_to_run()
    {
        var first = await Preview(Tenant(), Assign(), T0);
        var later = await Preview(Tenant(), Assign(), T0.AddMinutes(9));
        var comparison = M365PreviewSnapshot.Compare(first, later, T0.AddMinutes(9));
        Assert.Equal(new M365PreviewComparison(false, false, true), comparison);
    }

    [Fact]
    public async Task The_first_preview_is_stale_after_ten_minutes()
    {
        var first = await Preview(Tenant(), Assign(), T0);
        var later = await Preview(Tenant(), Assign(), T0.AddMinutes(10));
        Assert.False(M365PreviewSnapshot.Compare(first, later, T0.AddMinutes(10)).FirstIsStale);
        var stale = M365PreviewSnapshot.Compare(first, later, T0.AddMinutes(10).AddTicks(1));
        Assert.True(stale.FirstIsStale);
        Assert.False(stale.DiffersMaterially);
        Assert.False(stale.SafeToRun);
    }

    [Fact]
    public async Task A_read_time_in_the_future_counts_as_stale()
    {
        var first = await Preview(Tenant(), Assign(), T0.AddMinutes(1));
        Assert.True(M365PreviewSnapshot.Compare(first, first, T0).FirstIsStale);
    }

    [Fact]
    public async Task A_taken_seat_is_a_material_difference_even_when_a_seat_is_left()
    {
        var first = await Preview(Tenant(), Assign(), T0);
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(25, 23)).AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        var later = await Preview(provider, Assign(), T0.AddMinutes(1));
        Assert.True(later.Allowed);
        var comparison = M365PreviewSnapshot.Compare(first, later, T0.AddMinutes(1));
        Assert.True(comparison.DiffersMaterially);
        Assert.False(comparison.SafeToRun);
    }

    [Fact]
    public async Task Stale_and_different_are_reported_separately_and_together()
    {
        var first = await Preview(Tenant(), Assign(), T0);
        var provider = new FakeM365Provider().AddTenant(TenantA, "example.test").AddSku(TenantA, Sku(25, 25)).AddUser(TenantA, new FakeUser(Ada, "ada@example.test"));
        var later = await Preview(provider, Assign(), T0.AddMinutes(30));
        Assert.Equal(new M365PreviewComparison(true, true, false), M365PreviewSnapshot.Compare(first, later, T0.AddMinutes(30)));
    }

    [Fact]
    public async Task Two_identical_refusals_are_never_safe_to_run()
    {
        var provider = Tenant().AddUser(TenantA, new FakeUser(Bo, "bo@example.test") { AccountEnabled = false });
        var first = await Preview(provider, Assign("bo@example.test"), T0);
        var later = await Preview(provider, Assign("bo@example.test"), T0);
        var comparison = M365PreviewSnapshot.Compare(first, later, T0);
        Assert.False(comparison.DiffersMaterially);
        Assert.False(comparison.SafeToRun);
    }

    [Fact]
    public async Task An_edited_stored_snapshot_is_detected()
    {
        var first = await Preview(Tenant(), Assign(), T0);
        var later = await Preview(Tenant(), Assign(), T0);
        var facts = new Dictionary<string, string>(first.Facts) { ["seats_free"] = "9" };
        var edited = first with { Facts = facts };
        Assert.True(first.IsIntact);
        Assert.False(edited.IsIntact);
        Assert.True(M365PreviewSnapshot.Compare(edited, later, T0).DiffersMaterially);
        Assert.True(M365PreviewSnapshot.Compare(first, edited, T0).DiffersMaterially);
        Assert.False((first with { Allowed = false }).IsIntact);
        Assert.False((first with { TenantId = TenantB }).IsIntact);
    }

    // ---- the provider has no way to write

    [Fact]
    public void The_provider_interface_only_reads()
    {
        var methods = typeof(IM365Provider).GetMethods();
        Assert.Equal(7, methods.Length);
        Assert.All(methods, m =>
        {
            Assert.Matches("^(Find|Get).+Async$", m.Name);
            Assert.True(m.ReturnType.IsGenericType && m.ReturnType.GetGenericTypeDefinition() == typeof(Task<>));
            Assert.Equal(typeof(M365Read<>), m.ReturnType.GetGenericArguments()[0].GetGenericTypeDefinition());
            Assert.Equal(typeof(CancellationToken), m.GetParameters()[^1].ParameterType);
            Assert.Equal(typeof(string), m.GetParameters()[0].ParameterType);
        });
        Assert.Empty(typeof(IM365Provider).GetProperties());
        Assert.Empty(typeof(IM365Provider).GetEvents());
    }

    [Fact]
    public void The_fake_provider_lives_in_the_tests_only()
    {
        Assert.Equal(typeof(M365PreviewTests).Assembly, typeof(FakeM365Provider).Assembly);
        Assert.NotEqual(typeof(IM365Provider).Assembly, typeof(FakeM365Provider).Assembly);
        Assert.DoesNotContain(typeof(IM365Provider).Assembly.GetTypes(), t => t.Name.Contains("Fake", StringComparison.Ordinal));
    }
}
