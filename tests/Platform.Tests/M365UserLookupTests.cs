using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.M365;
using static Platform.Tests.FakeM365Directory;

namespace Platform.Tests;

public sealed class M365UserLookupTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly AuthenticatedUserContext Admin = new() { IsPartnerUser = true, Roles = ["Partner.Admin"] };
    private static Customer Customer(string tenant = First) => new() { Id = Guid.NewGuid(), TenantId = tenant };
    private static Task<UserLookupResult> Lookup(FakeM365Directory directory, string? prefix = "Ex", string tenant = First)
        => new UserLookupService(directory).SearchAsync(Admin, Customer(tenant), prefix, Token);

    [Theory]
    [InlineData(true, "Partner.DeviceOperator")]
    [InlineData(true, "Partner.admin")]
    [InlineData(false, "Customer.Admin")]
    [InlineData(false, "Partner.Admin")]
    public async Task Both_reads_require_exact_partner_admin(bool partner, string role)
    {
        await RefusedBeforeReading(new() { IsPartnerUser = partner, Roles = [role] }, Customer(), "forbidden");
    }

    [Fact]
    public async Task Both_reads_refuse_unavailable_or_unknown_customers()
    {
        var customer = Customer();
        customer.Status = "suspended";
        await RefusedBeforeReading(Admin, customer, "customer_invalid");
        await RefusedBeforeReading(Admin, Customer(""), "customer_invalid");
        await RefusedBeforeReading(Admin, Customer(Guid.Empty.ToString()), "customer_invalid");
    }

    private static async Task RefusedBeforeReading(AuthenticatedUserContext actor, Customer customer, string code)
    {
        var directory = new FakeM365Directory();
        var provider = new FakeM365Provider().AddTenant(First);
        var users = await new UserLookupService(directory).SearchAsync(actor, customer, "Ex", Token);
        var seats = await new SeatOverviewService(provider).ReadAsync(actor, customer, null, Token);
        Assert.Equal(code, users.Failure?.Code);
        Assert.Equal(code, seats.Failure?.Code);
        Assert.False(users.NoMatch);
        Assert.Empty(users.Users);
        Assert.Null(seats.Seats);
        Assert.Equal(0, directory.Calls);
        Assert.Empty(provider.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData(" x ")]
    [InlineData("🙂")]
    [InlineData("ab\rcd")]
    public async Task A_full_list_or_short_prefix_is_never_sent(string? prefix)
    {
        var directory = new FakeM365Directory();
        var result = await Lookup(directory, prefix);
        Assert.False(result.NoMatch);
        Assert.Equal("invalid_prefix", result.Failure?.Code);
        Assert.Equal(0, directory.Calls);
    }

    [Fact]
    public async Task Only_a_complete_empty_result_means_no_match()
    {
        var result = await Lookup(new(), "ample");
        Assert.True(result.NoMatch);
        Assert.True(result.Complete);
        Assert.NotNull(result.ReadAt);
        var empty = await Lookup(new() { Script = _ => new([], "next"), FailOn = 2 });
        Assert.False(empty.Complete);
        Assert.False(empty.NoMatch);
        Assert.Empty(empty.Users);
    }

    [Fact]
    public async Task Same_name_in_different_tenants_does_not_mix_results()
    {
        var service = new UserLookupService(new FakeM365Directory());
        var first = await service.SearchAsync(Admin, Customer(), " example one ", Token);
        var second = await service.SearchAsync(Admin, Customer(Second), "EXAMPLE ONE", Token);
        Assert.Equal("one@first.test", Assert.Single(first.Users).Address);
        Assert.Equal("one@second.test", Assert.Single(second.Users).Address);
    }

    [Theory]
    [InlineData("O'Example + & #%")]
    [InlineData("SPECIAL+tag@")]
    public async Task Special_characters_are_literal_in_a_name_or_address(string prefix)
    {
        var directory = new FakeM365Directory();
        var result = await Lookup(directory, prefix);
        Assert.True(result.Complete);
        Assert.Equal("special+tag@first.test", Assert.Single(result.Users).Address);
        Assert.True((await Lookup(directory, "O') or true or ('")).NoMatch);
    }

    [Fact]
    public async Task Reads_all_pages_with_assignment_source_error_disabled_guest_and_unknown_fields()
    {
        var directory = new FakeM365Directory();
        var result = await Lookup(directory);
        Assert.True(result.Complete);
        Assert.False(result.NoMatch);
        Assert.Equal(3, directory.Calls);
        Assert.Equal(3, result.Users.Count);
        Assert.True(result.Users[0].AccountEnabled);
        Assert.Equal(M365UserType.Member, result.Users[0].UserType);
        Assert.Equal(new M365DirectoryLicense(Product, M365AssignmentSource.Direct, M365AssignmentState.Active), result.Users[0].Licenses![0]);
        Assert.Equal(new M365DirectoryLicense(Product, M365AssignmentSource.Group, M365AssignmentState.Error), result.Users[0].Licenses![1]);
        Assert.False(result.Users[1].AccountEnabled);
        Assert.Equal(M365UserType.Guest, result.Users[1].UserType);
        Assert.Empty(result.Users[1].Licenses!);
        Assert.Null(result.Users[2].Licenses);
        Assert.Null(result.Users[2].AccountEnabled);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Wrong_tenant_on_any_page_discards_every_match(int page)
    {
        var directory = new FakeM365Directory { WrongTenantOn = page };
        var result = await Lookup(directory);
        Assert.Equal("tenant_mismatch", result.Failure?.Code);
        Assert.False(result.NoMatch);
        Assert.Empty(result.Users);
        Assert.Equal(page, directory.Calls);
    }

    [Theory]
    [InlineData(M365FaultKind.Throttled, "provider_throttled")]
    [InlineData(M365FaultKind.ConsentMissing, "consent_missing")]
    [InlineData(M365FaultKind.Forbidden, "provider_forbidden")]
    [InlineData(M365FaultKind.SessionEnded, "session_ended")]
    [InlineData(M365FaultKind.Timeout, "provider_timeout")]
    public async Task Failure_on_page_two_marks_the_first_page_incomplete(M365FaultKind fault, string code)
    {
        var directory = new FakeM365Directory { FailOn = 2, Fault = fault };
        var result = await Lookup(directory);
        Assert.False(result.Complete);
        Assert.False(result.NoMatch);
        Assert.Equal(code, result.Failure?.Code);
        Assert.Single(result.Users);
        Assert.Equal(2, directory.Calls);
        if (fault == M365FaultKind.Throttled) Assert.Contains("3 minutes", result.Failure!.Message);
    }

    [Fact]
    public async Task A_broad_prefix_stops_at_the_limit_without_exposing_a_cursor()
    {
        var directory = new FakeM365Directory { PageSize = 10 };
        for (var i = 0; i < UserLookupService.MaxResults; i++)
            directory.Users.Add(new($"Example {i}", null, true, M365UserType.Member, []));
        var result = await Lookup(directory);
        Assert.Equal("limit", result.Failure?.Code);
        Assert.Equal(UserLookupService.MaxResults, result.Users.Count);
        Assert.Equal(3, directory.Calls);
    }

    [Fact]
    public async Task Repeated_or_endless_cursors_and_unfiltered_pages_cannot_give_a_complete_result()
    {
        var repeated = new FakeM365Directory { Script = _ => new([], "again") };
        Assert.False((await Lookup(repeated)).Complete);
        Assert.Equal(2, repeated.Calls);
        var endless = new FakeM365Directory { Script = i => new([], i.ToString()) };
        Assert.False((await Lookup(endless)).NoMatch);
        Assert.InRange(endless.Calls, 1, 25);
        var unfiltered = await Lookup(new() { Script = _ => new([new("Other", null, true, M365UserType.Member, [])], null) });
        Assert.Empty(unfiltered.Users);
        Assert.False(unfiltered.Complete);
    }

    [Fact]
    public async Task No_log_or_audit_dependency_and_no_personal_data_in_diagnostics_or_propagated_errors()
    {
        var constructor = Assert.Single(typeof(UserLookupService).GetConstructors());
        Assert.Equal(new[] { typeof(IM365DirectoryReader), typeof(TimeProvider) }, constructor.GetParameters().Select(p => p.ParameterType));
        var directory = new FakeM365Directory();
        var result = await Lookup(directory, "one@");
        var user = Assert.Single(result.Users);
        var page = new M365DirectoryPage([user], user.Name);
        var failed = await Lookup(new() { Script = _ => throw new InvalidOperationException($"{user.Name} {user.Address}") }, "one@");
        Assert.False(failed.NoMatch);
        Assert.Equal("incomplete", failed.Failure?.Code);
        var diagnostic = $"{result} {page} {user} {user.Licenses![0]} {failed.Failure}";
        Assert.DoesNotContain("Example", diagnostic);
        Assert.DoesNotContain("one@", diagnostic);
        Assert.DoesNotContain(Product.ToString(), diagnostic);
    }
}
