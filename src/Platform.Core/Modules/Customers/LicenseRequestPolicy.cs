using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

/// <summary>A licence request that the customer's policy or the request rules refuse. The message is safe to show.</summary>
public sealed class LicenseRequestRejectedException(string message, bool isForbidden = false) : InvalidOperationException(message)
{
    /// <summary>True when the customer's commerce mode refuses the request, false when the request itself is invalid.</summary>
    public bool IsForbidden { get; } = isForbidden;
}

public sealed class RequestConflictException(string status, string message = "This request has changed. Check its current status before trying again.")
    : InvalidOperationException(message)
{
    public string Status { get; } = status;
}

/// <summary>
/// Decides whether a licence request may be recorded. The browser applies the same rules, but only this check counts.
/// </summary>
public static class LicenseRequestPolicy
{
    public const string ViewOnlyMode = "view_only";
    /// <summary>Set by the sync when Partner Center stops returning a stored subscription. Its real state is unknown.</summary>
    public const string NotReturnedStatus = "not_returned";
    private const int MaxIdentifierLength = 256;
    private const int MaxNoteLength = 2000;

    public static readonly IReadOnlyList<string> WaitingStates =
        ["renewal_pending", "pending_approval", "blocked_provider_writes_disabled", "pending_confirmation", "draft"];

    public static string InitialStatus(string mode) => mode switch
    {
        "self_service" => "approved",
        "approval_required" => "pending_approval",
        _ => throw new LicenseRequestRejectedException("Requests are turned off for this customer.", isForbidden: true)
    };

    // The marker is set only after checking an entitlement. Editable names never identify an Azure request.
    public static IQueryable<LicenseCommerceAction> AzureRequests(IQueryable<LicenseCommerceAction> actions, bool azure = true) =>
        actions.Where(a => azure == (a.ActionType == "azure_plan_create" || a.ActionType == "azure_subscription_create" ||
            ((a.ActionType == "cancel" || a.ActionType == "suspend" || a.ActionType == "reactivate") &&
             a.Metadata != null && EF.Functions.JsonContains(a.Metadata, """{"azureSubscription":true}"""))));

    public static IQueryable<LicenseCommerceAction> VisibleRequests(IQueryable<LicenseCommerceAction> actions,
        bool canOpenAzure, bool azureOnly = false) =>
        azureOnly || !canOpenAzure ? AzureRequests(actions, azureOnly) : actions;

    public static IQueryable<LicenseSubscription> VisibleSubscriptions(IQueryable<LicenseSubscription> subscriptions, bool canOpenAzure) =>
        canOpenAzure ? subscriptions : subscriptions.Where(s => !s.IsAzurePlan &&
            (s.RawPayload == null || !EF.Functions.JsonContains(s.RawPayload, AzureInventoryService.PlanType)));

    /// <summary>Events that recorded an Azure request in full, so its history stays readable after it was deleted.</summary>
    public static IQueryable<AuditEvent> AzureRequestEvents(IQueryable<AuditEvent> events) =>
        events.Where(e => (e.Action == "licenses.commerce_action.created" || e.Action == "licenses.commerce_action.deleted") &&
            (EF.Functions.JsonContains(e.Detail!, """{"ActionType":"azure_plan_create"}""") ||
             EF.Functions.JsonContains(e.Detail!, """{"ActionType":"azure_subscription_create"}""") ||
             EF.Functions.JsonContains(e.Detail!, """{"AzureSubscription":true}""") ||
             EF.Functions.JsonContains(e.Detail!, """{"metadata":{"AzureSubscription":true}}""")));

    public static bool IsAdmin(AuthenticatedUserContext actor) =>
        actor.IsPartnerUser && actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal);

    private static bool CanWithdraw(LicenseCommerceAction request, AuthenticatedUserContext actor) =>
        IsAdmin(actor) || (!actor.IsPartnerUser && actor.Customer?.Id == request.CustomerId && CustomerRoles.CanRequestLicenses(actor.Roles) &&
            (request.CreatedByUserId == actor.UserId || actor.Roles.Contains(CustomerRoles.Admin, StringComparer.Ordinal)));

    private static bool IsLicense(LicenseCommerceAction request, bool azureSubscription) =>
        !azureSubscription && (request.ActionType == "buy" || TargetsExistingSubscription(request.ActionType));

    public static readonly TimeSpan ReopenWindow = TimeSpan.FromDays(30);

    public static string? ReopenBlock(LicenseCommerceAction request, DateTimeOffset now, bool azureSubscription, bool confirmed, long? expectedTotal = null)
    {
        if (request.Status != "executed" || !IsLicense(request, azureSubscription))
            return "Only completed license requests can be reopened. Check the current status in Orders.";
        if (request.RequestedSeatDelta != null && expectedTotal == null)
            return "The target total was not recorded. Check the seat count in Partner Center before requesting another change.";
        if (request.ExecutedAt is not { } completed || completed > now || now - completed > ReopenWindow)
            return "You can reopen a request only within 30 days of completion. Check the completion date in Orders.";
        if (confirmed)
            return "Partner Center already confirmed this change. Check the subscription before recording a new request.";
        if (request.RenewalDate <= SubscriptionDates.LocalDate(now))
            return "The renewal date has arrived. Check the current term and record a new request if needed.";
        return null;
    }

    public static bool CanChange(LicenseCommerceAction request, AuthenticatedUserContext actor, string decision, bool azureSubscription = false)
    {
        var waiting = WaitingStates.Contains(request.Status);
        var approved = request.Status is "approved" or "renewal_approved";
        // A list may show a difference before the hourly run stores it.
        var review = request.RenewalReviewReason != null && (waiting || approved);
        return decision switch
        {
            "approve" => waiting && !review && IsAdmin(actor),
            "reject" => (waiting || approved && IsLicense(request, azureSubscription)) && IsAdmin(actor),
            "reopen" => request.Status == "executed" && IsLicense(request, azureSubscription) && IsAdmin(actor),
            "complete" => (approved || review) && IsAdmin(actor),
            "cancel" => (waiting && CanWithdraw(request, actor)) ||
                (approved || request.Status == "executing" && IsLicense(request, azureSubscription)) && IsAdmin(actor),
            "delete" => (waiting || request.Status is "rejected" or "cancelled") && IsAdmin(actor),
            _ => false
        };
    }

    /// <summary>A null target denotes physical deletion. This policy never initiates provider work.</summary>
    public static string? NextStatus(LicenseCommerceAction request, AuthenticatedUserContext actor, string decision, string? note, bool azureSubscription = false)
    {
        if (!IsAdmin(actor) && (decision != "cancel" || !CanWithdraw(request, actor)))
            throw new LicenseRequestRejectedException("You do not have permission to change this request.", isForbidden: true);

        var next = decision switch
        {
            "approve" => request.Status == "renewal_pending" ? "renewal_approved" : "approved",
            "reject" => "rejected",
            "reopen" => request.RenewalDate == null ? "approved" : "renewal_approved",
            "complete" => "executed",
            "cancel" => "cancelled",
            "delete" => null,
            _ => throw new LicenseRequestRejectedException("Choose a valid request decision.")
        };
        if (!CanChange(request, actor, decision, azureSubscription)) throw new RequestConflictException(request.Status);
        if (decision == "complete" && request.RenewalReviewAt != null && string.IsNullOrWhiteSpace(note))
            throw new LicenseRequestRejectedException("Enter a note confirming what you scheduled in Partner Center.");
        if (decision == "reopen" && string.IsNullOrWhiteSpace(note))
            throw new LicenseRequestRejectedException("Enter a note explaining why you are reopening this request.");
        if (decision == "reject" && request.Status is "approved" or "renewal_approved" && string.IsNullOrWhiteSpace(note))
            throw new LicenseRequestRejectedException("Explain why the request could not be completed.");
        if (decision == "reject" && string.IsNullOrWhiteSpace(note))
            throw new LicenseRequestRejectedException("Enter a reason for rejecting this request.");
        if (note?.Length > 500)
            throw new LicenseRequestRejectedException("Shorten the decision note to 500 characters or fewer.");
        return next;
    }

    private static readonly HashSet<string> ActionTypes = new(StringComparer.Ordinal)
    {
        "buy", "change_quantity", "suspend", "reactivate", "cancel", "azure_plan_create", "azure_subscription_create"
    };

    private static readonly HashSet<string> SubscriptionActionTypes = new(StringComparer.Ordinal)
    {
        "change_quantity", "suspend", "reactivate", "cancel"
    };

    private static readonly HashSet<string> CommerceModes = new(StringComparer.Ordinal)
    {
        ViewOnlyMode, "self_service", "approval_required"
    };

    public static bool AllowsRequests(string? commerceMode) =>
        commerceMode is not null && CommerceModes.Contains(commerceMode) && commerceMode != ViewOnlyMode;

    public static bool TargetsExistingSubscription(string actionType) => SubscriptionActionTypes.Contains(actionType);

    public static bool IsNoLongerListed(string? status) => status?.Trim().ToLowerInvariant() is "deleted" or NotReturnedStatus;

    /// <summary>Returns the trimmed request with only the fields its action uses.</summary>
    public static CreateLicenseCommerceActionInput Normalize(CreateLicenseCommerceActionInput input)
    {
        var actionType = (input.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        var usesQuantity = actionType is "buy" or "change_quantity";

        return new CreateLicenseCommerceActionInput
        {
            AtRenewal = input.AtRenewal,
            RenewalDate = input.RenewalDate,
            ActionType = actionType,
            PartnerCenterSubscriptionId = SubscriptionActionTypes.Contains(actionType) ? TrimToNull(input.PartnerCenterSubscriptionId) : null,
            RequestedQuantity = usesQuantity ? input.RequestedQuantity : null,
            RequestedSeatDelta = actionType == "change_quantity" ? input.RequestedSeatDelta : null,
            TargetOfferId = TrimToNull(input.TargetOfferId),
            TargetSkuId = TrimToNull(input.TargetSkuId),
            TargetAzureSubscriptionName = TrimToNull(input.TargetAzureSubscriptionName),
            ConfirmationNote = TrimToNull(input.ConfirmationNote),
            ProductTitle = TrimToNull(input.ProductTitle),
            TermDuration = input.TermDuration,
            BillingPlan = input.BillingPlan,
            AssignedSeats = input.AssignedSeats,
            AssignedSeatsReadAt = input.AssignedSeatsReadAt
        };
    }

    public static void ValidateRequest(string? commerceMode, CreateLicenseCommerceActionInput input)
    {
        if (commerceMode is null || !CommerceModes.Contains(commerceMode))
        {
            throw new LicenseRequestRejectedException("Customer license commerce mode is invalid.");
        }

        if (commerceMode == ViewOnlyMode)
        {
            throw new LicenseRequestRejectedException("Requests are turned off for this customer. Contact your partner to change this.", isForbidden: true);
        }

        if (!ActionTypes.Contains(input.ActionType))
        {
            throw new LicenseRequestRejectedException("Unsupported license commerce action type.");
        }

        if (new[] { input.PartnerCenterSubscriptionId, input.TargetOfferId, input.TargetSkuId, input.TargetAzureSubscriptionName }
                .Any(value => value?.Length > MaxIdentifierLength)
            || input.ConfirmationNote?.Length > MaxNoteLength || input.ProductTitle?.Length > 200)
        {
            throw new LicenseRequestRejectedException("One of the values in this request is too long. Shorten it and try again.");
        }

        if (input.TermDuration is not (null or "P1M" or "P1Y" or "P3Y") ||
            input.BillingPlan is not (null or "Monthly" or "Annual" or "Triennial" or "None"))
            throw new LicenseRequestRejectedException("Choose a supported term and billing plan.");

        switch (input.ActionType)
        {
            case "buy":
                if (input.TargetOfferId is null && input.TargetSkuId is null)
                {
                    throw new LicenseRequestRejectedException("Choose a product before you submit this request.");
                }

                if (input.RequestedQuantity is not > 0)
                {
                    throw new LicenseRequestRejectedException("Enter a quantity of at least 1.");
                }

                break;

            case "azure_subscription_create" when input.TargetAzureSubscriptionName is null:
                throw new LicenseRequestRejectedException("Enter a name for the new Azure subscription.");
        }
    }

    public static void EnsureAllowed(string? commerceMode, CreateLicenseCommerceActionInput input, LicenseSubscription? subscription)
    {
        ValidateRequest(commerceMode, input);
        if (!TargetsExistingSubscription(input.ActionType))
        {
            return;
        }

        if (input.PartnerCenterSubscriptionId is null)
        {
            throw new LicenseRequestRejectedException("Choose the subscription you want to change.");
        }

        if (subscription is null)
        {
            throw new LicenseRequestRejectedException("This subscription was not found for this customer. Sync licenses and try again.");
        }

        if (IsNoLongerListed(subscription.Status))
        {
            throw new LicenseRequestRejectedException("Microsoft no longer lists this subscription, so it cannot be changed.");
        }

        if (subscription.IsAzurePlan)
            throw new LicenseRequestRejectedException("Open Azure to request changes to subscriptions under this plan.");

        EnsureStatus(input.ActionType, subscription.Status);
        if (input.ActionType == "change_quantity")
        {
            if (IsUsageBased(subscription))
                throw new LicenseRequestRejectedException(
                    "This item is billed by use and has no seats, so its quantity cannot be changed. To stop it, request a suspension or cancellation.");
            EnsureQuantityChange(input, subscription);
        }
    }

    public static PartnerCenterAzureEntitlement? AzureTarget(CreateLicenseCommerceActionInput input, AzureInventory inventory)
    {
        if (inventory.Plans is null)
            throw new LicenseRequestRejectedException("Sync the license inventory before requesting Azure changes.");
        if (input.ActionType == "azure_plan_create")
        {
            if (inventory.Plans.Count != 0)
                throw new LicenseRequestRejectedException("This customer already has an Azure plan. Request a subscription instead.");
            return null;
        }
        if (input.ActionType == "azure_subscription_create")
        {
            if (inventory.Plans.Count == 0)
                throw new LicenseRequestRejectedException("Request an Azure plan before requesting a subscription.");
            return null;
        }

        if (!Guid.TryParse(input.PartnerCenterSubscriptionId, out var id) ||
            inventory.Plans.SelectMany(plan => plan.Subscriptions).FirstOrDefault(s => s.Id == id) is not { } target)
            throw new LicenseRequestRejectedException("Choose a subscription from this customer’s Azure inventory.");

        EnsureStatus(input.ActionType, target.Status);
        return target;
    }

    private const string LegacyAzureOffer = "MS-AZR-0145P";

    /// <summary>
    /// True for items billed by use, which have no seats: Azure plans, legacy Azure offers and anything Microsoft marks as usage billing.
    /// Judged from the stored Partner Center snapshot, never from the editable name. The single place that decides this.
    /// </summary>
    public static bool IsUsageBased(LicenseSubscription subscription)
    {
        if (subscription.IsAzurePlan || string.Equals(subscription.OfferId?.Trim(), LegacyAzureOffer, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrWhiteSpace(subscription.RawPayload)) return false;
        try
        {
            using var document = JsonDocument.Parse(subscription.RawPayload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            bool Text(JsonElement element, string name, string expected) =>
                element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && string.Equals(value.GetString()?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
            return Text(root, "billingType", "usage")
                || Text(root, "offerId", LegacyAzureOffer)
                || Text(root, "unitType", "Usage-based")
                // The type alone is not enough: reservations and savings plans are Azure items with another subtype.
                || (root.TryGetProperty("productType", out var type) && Text(type, "id", "Azure")
                    && type.TryGetProperty("subType", out var subtype) && Text(subtype, "id", "Azure"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void EnsureStatus(string action, string? status)
    {
        var state = status?.Trim().ToLowerInvariant();
        if (action == "reactivate" && state != "suspended")
            throw new LicenseRequestRejectedException("Only suspended subscriptions can be reactivated. Refresh the list and check the status.");
        if (action != "reactivate" && state != "active")
            throw new LicenseRequestRejectedException("This change needs an active subscription. Refresh the list and check the status.");
    }

    private static void EnsureQuantityChange(CreateLicenseCommerceActionInput input, LicenseSubscription subscription)
    {
        if (input.RequestedQuantity is null == input.RequestedSeatDelta is null)
        {
            throw new LicenseRequestRejectedException("Enter either the new quantity or the number of seats to add or remove.");
        }

        if (subscription.Quantity is null && input.RequestedSeatDelta < 0)
        {
            throw new LicenseRequestRejectedException("The current number of seats is not known. Enter the new total instead.");
        }

        long? target = input.RequestedQuantity ?? (long?)subscription.Quantity + input.RequestedSeatDelta;
        if (target < 1)
        {
            throw new LicenseRequestRejectedException("The new quantity must be at least 1. To remove every seat, request a cancellation.");
        }

        if (input.RequestedSeatDelta == 0 || (target is not null && target == subscription.Quantity))
        {
            throw new LicenseRequestRejectedException("The new quantity is the same as the current quantity.");
        }
    }

    private static string? TrimToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
