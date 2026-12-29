using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class LicenseRequestPolicyTests
{
    private static readonly LicenseSubscription TenSeats = new() { PartnerCenterSubscriptionId = "sub-1", Quantity = 10, Status = "active" };

    [Fact]
    public void View_only_customers_cannot_record_a_request()
    {
        var error = Assert.Throws<LicenseRequestRejectedException>(() => Check(Buy(1), mode: "view_only"));
        Assert.True(error.IsForbidden);
        Assert.False(LicenseRequestPolicy.AllowsRequests("view_only"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("anything")]
    public void Unknown_commerce_modes_are_refused(string? mode)
    {
        Assert.Throws<LicenseRequestRejectedException>(() => Check(Buy(1), mode: mode));
        Assert.False(LicenseRequestPolicy.AllowsRequests(mode));
    }

    [Theory]
    [InlineData("self_service")]
    [InlineData("approval_required")]
    public void Valid_requests_are_accepted(string mode)
    {
        Check(Buy(25), mode: mode);
        Check(Change(quantity: 9), TenSeats, mode);
        Check(Change(delta: -9), TenSeats, mode);
        Check(new() { ActionType = "cancel", PartnerCenterSubscriptionId = "sub-1" }, TenSeats, mode);
        Check(new() { ActionType = "azure_plan_create" }, mode: mode);
        Check(new() { ActionType = "azure_subscription_create", TargetAzureSubscriptionName = "Sandbox" }, mode: mode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Buying_needs_a_positive_quantity(int? quantity) =>
        Assert.Throws<LicenseRequestRejectedException>(() => Check(Buy(quantity)));

    [Fact]
    public void Buying_needs_a_product() =>
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "buy", RequestedQuantity = 1 }));

    [Theory]
    [InlineData("change_quantity")]
    [InlineData("suspend")]
    [InlineData("reactivate")]
    [InlineData("cancel")]
    public void Changes_need_a_subscription_of_this_customer(string actionType)
    {
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = actionType, RequestedQuantity = 5 }));
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = actionType, RequestedQuantity = 5, PartnerCenterSubscriptionId = "other" }, subscription: null));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(null, -10)]
    [InlineData(10, null)]
    [InlineData(null, 0)]
    [InlineData(null, null)]
    [InlineData(5, 5)]
    [InlineData(null, int.MinValue)]
    public void Quantity_changes_must_leave_a_different_positive_quantity(int? quantity, int? delta) =>
        Assert.Throws<LicenseRequestRejectedException>(() => Check(Change(quantity, delta), TenSeats));

    [Fact]
    public void Seats_cannot_be_removed_from_an_unknown_quantity()
    {
        var unknown = new LicenseSubscription { PartnerCenterSubscriptionId = "sub-1", Quantity = null, Status = "active" };

        Assert.Throws<LicenseRequestRejectedException>(() => Check(Change(delta: -1), unknown));
        Check(Change(delta: 1), unknown);
        Check(Change(quantity: 5), unknown);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("not_returned")]
    public void Subscriptions_microsoft_no_longer_lists_cannot_be_changed(string status) =>
        Assert.Throws<LicenseRequestRejectedException>(() => Check(Change(quantity: 5), new() { PartnerCenterSubscriptionId = "sub-1", Quantity = 10, Status = status }));

    [Theory]
    [InlineData(" Active ", "change_quantity", true)]
    [InlineData("active", "suspend", true)]
    [InlineData("active", "cancel", true)]
    [InlineData("active", "reactivate", false)]
    [InlineData(" SUSPENDED ", "reactivate", true)]
    [InlineData("suspended", "change_quantity", false)]
    [InlineData("suspended", "suspend", false)]
    [InlineData("suspended", "cancel", false)]
    [InlineData("expired", "cancel", false)]
    [InlineData(null, "suspend", false)]
    public void Only_active_subscriptions_can_change_and_only_suspended_ones_can_reactivate(string? status, string action, bool allowed)
    {
        var row = new LicenseSubscription { Status = status, PartnerCenterSubscriptionId = "sub-1", Quantity = 3 };
        var input = new CreateLicenseCommerceActionInput { ActionType = action, PartnerCenterSubscriptionId = "sub-1", RequestedQuantity = 4 };
        if (allowed) Check(input, row);
        else Assert.Throws<LicenseRequestRejectedException>(() => Check(input, row));
        row.IsAzurePlan = true;
        Assert.Contains("Azure", Assert.Throws<LicenseRequestRejectedException>(() => Check(input, row)).Message);
    }

    [Fact]
    public void Unsupported_actions_and_oversized_values_are_refused()
    {
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "azure_billing_scope_request" }));
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "azure_plan_create", ConfirmationNote = new string('x', 2001) }));
    }

    [Fact]
    public void Normalizing_keeps_only_the_fields_the_action_uses()
    {
        var result = LicenseRequestPolicy.Normalize(new()
        {
            ActionType = " CANCEL ",
            PartnerCenterSubscriptionId = " sub-1 ",
            RequestedQuantity = 25,
            RequestedSeatDelta = 5,
            ConfirmationNote = "  "
        });

        Assert.Equal("cancel", result.ActionType);
        Assert.Equal("sub-1", result.PartnerCenterSubscriptionId);
        Assert.Null(result.RequestedQuantity);
        Assert.Null(result.RequestedSeatDelta);
        Assert.Null(result.ConfirmationNote);
    }

    [Theory]
    [InlineData("self_service", "approved")]
    [InlineData("approval_required", "pending_approval")]
    public void Initial_state_depends_on_commerce_mode_only(string mode, string expected) =>
        Assert.Equal(expected, LicenseRequestPolicy.InitialStatus(mode));

    [Fact]
    public void Optional_product_information_is_validated_and_cannot_replace_the_identifier()
    {
        foreach (var term in new[] { "P1M", "P1Y", "P3Y" })
        foreach (var billing in new[] { "Monthly", "Annual", "Triennial", "None" })
            Check(new() { ActionType = "buy", TargetSkuId = "SKU", RequestedQuantity = 1, ProductTitle = new string('x', 200), TermDuration = term, BillingPlan = billing });
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "buy", ProductTitle = "Office", RequestedQuantity = 1 }));
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "buy", TargetSkuId = "SKU", RequestedQuantity = 1, ProductTitle = new string('x', 201) }));
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "buy", TargetSkuId = "SKU", RequestedQuantity = 1, TermDuration = "P13M" }));
        Assert.Throws<LicenseRequestRejectedException>(() => Check(new() { ActionType = "buy", TargetSkuId = "SKU", RequestedQuantity = 1, BillingPlan = "Daily" }));
    }

    private static void Check(CreateLicenseCommerceActionInput input, LicenseSubscription? subscription = null, string? mode = "self_service") =>
        LicenseRequestPolicy.EnsureAllowed(mode, LicenseRequestPolicy.Normalize(input), subscription);

    private static CreateLicenseCommerceActionInput Buy(int? quantity) => new() { ActionType = "buy", TargetOfferId = "offer", RequestedQuantity = quantity };

    private static CreateLicenseCommerceActionInput Change(int? quantity = null, int? delta = null) =>
        new() { ActionType = "change_quantity", PartnerCenterSubscriptionId = "sub-1", RequestedQuantity = quantity, RequestedSeatDelta = delta };
}
