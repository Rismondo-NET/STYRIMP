using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    private sealed record Decision(string DecisionType, DateTimeOffset At, Guid? UserId, string DisplayName, bool Partner, string? Note)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? PreviousExecutedAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LicenseVerification? PreviousVerification { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool CouldNotComplete { get; init; }
    }
    private sealed record Creator(string Name, string Email, Guid? CustomerId);

    private sealed class RequestMetadata
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonNumberHandling(JsonNumberHandling.Strict)]
        public long? ExpectedTotal { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RequestedChange? RequestedChange { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LicenseVerification? Verification { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RenewalOffer? RenewalOffer { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? AttemptedAt { get; set; }
        public string? CommerceMode { get; init; }
        public bool ProviderWritesEnabled { get; init; }
        public string? Note { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? OfferChecked { get; init; }
        public string? ProductTitle { get; init; }
        public string? TermDuration { get; init; }
        public string? BillingPlan { get; init; }
        public bool AzureSubscription { get; init; }
        public bool PartnerCreated { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? SeatReduction { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AssignedSeatsEntry? AssignedSeats { get; set; }
        public List<Decision> Decisions { get; init; } = [];

        // Preserve other fields on pre-workflow rows.
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OriginalMetadata { get; init; }
        [JsonIgnore]
        public bool Unreadable { get; init; }

        // A legacy value may be valid JSON without having today's shape. Only an
        // administrator withdrawing the request can replace it, keeping it verbatim.
        public static RequestMetadata ForDisplay(string? metadata)
        {
            if (metadata == null) return new();
            try
            {
                var data = JsonSerializer.Deserialize<RequestMetadata>(metadata, JsonSerializerOptions.Web);
                if (data?.Decisions != null && data.Decisions.All(d => d != null) &&
                    data.ExpectedTotal is not (<= 0 or > int.MaxValue) &&
                    (data.Verification == null || data.Verification.State is "pending" or "confirmed" or "differs" or "uncheckable"))
                    return data;
            }
            catch (JsonException) { }
            // The entitlement marker must survive a broken decision history.
            var azureSubscription = false;
            try
            {
                using var document = JsonDocument.Parse(metadata);
                azureSubscription = document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("azureSubscription", out var marker) && marker.ValueKind == JsonValueKind.True;
            }
            catch (JsonException) { }
            return new()
            {
                Unreadable = true, AzureSubscription = azureSubscription,
                Verification = new("uncheckable", Reason: "The request details could not be read. Check Partner Center.")
            };
        }
    }

    // A seat delta has a fixed target captured when the request was made. Never add it again after a sync.
    public static (string? Term, string? Plan, int Quantity, int Seats)? EstimateSelection(
        LicenseCommerceAction action, LicenseSubscription? subscription)
    {
        var data = RequestMetadata.ForDisplay(action.Metadata);
        if (data.Unreadable || data.AzureSubscription || action.RenewalDate != null) return null;
        if (action.ActionType == "buy" && action.RequestedQuantity is > 0 and int count && action.RequestedSeatDelta == null)
            return (data.TermDuration, data.BillingPlan, count, count);
        if (action.ActionType != "change_quantity" || subscription?.Quantity is not (> 0 and int current) ||
            action.RequestedQuantity.HasValue == action.RequestedSeatDelta.HasValue ||
            !TryGetExpectedTotal(action, data, out var total) || total == null ||
            !RequestedChange.Consistent(subscription, action.TargetOfferId, action.TargetSkuId, data.TermDuration, data.BillingPlan) ||
            data.RequestedChange?.Before?.Id?.Offer is { } offer && RenewalOffer.From(subscription) != offer)
            return null;
        var reduction = action.RequestedSeatDelta < 0 || data.RequestedChange?.Before?.Seats > total;
        var added = reduction ? 0 : Math.Max(0, (int)total - current);
        return (subscription.TermDuration, subscription.BillingCycle, (int)total, added);
    }

    public static (string? State, DateTimeOffset? LastAttempt) VerificationQueueEntry(LicenseCommerceAction action, DateTimeOffset now)
    {
        var data = RequestMetadata.ForDisplay(action.Metadata);
        var check = VerificationData(action, now, data).Check;
        return (check is { State: "uncheckable", ChecksAgain: true } ? "pending" : check?.State, data.AttemptedAt ?? check?.ReadAt);
    }

    public static (long? Expected, RenewalOffer? Offer, LicenseVerification? Check) VerificationData(
        LicenseCommerceAction action, DateTimeOffset now) => VerificationData(action, now, RequestMetadata.ForDisplay(action.Metadata));

    private static bool TryGetExpectedTotal(LicenseCommerceAction action, RequestMetadata data, out long? total)
    {
        total = data.ExpectedTotal ?? action.RequestedQuantity;
        var deltaTotal = (long?)action.RenewalSeats + action.RequestedSeatDelta;
        return (action.RequestedQuantity == null || total == action.RequestedQuantity) &&
            (deltaTotal == null || total == deltaTotal) &&
            (data.Verification?.ExpectedTotal == null || data.Verification.ExpectedTotal == total) &&
            (action.ActionType == "change_quantity" ? total is > 0 and <= int.MaxValue : total == null);
    }

    private static (long? Expected, RenewalOffer? Offer, LicenseVerification? Check) VerificationData(
        LicenseCommerceAction action, DateTimeOffset now, RequestMetadata data)
    {
        var check = data.Verification;
        if (!TryGetExpectedTotal(action, data, out var total) || action.ExecutedAt is not { } completed ||
            data.RenewalOffer is { } offer && offer != RenewalOffer.From(offer.Product, offer.Sku, offer.Term, offer.Cycle) ||
            check?.State == "confirmed" && (check.ReadAt is not { } read || read <= completed || read > now ||
                DateOnly.FromDateTime(read.UtcDateTime) < action.RenewalDate || check.MatchesAtLastCheck ||
                check.ExpectedTotal != total || !MatchesOutcome(action, check.Observed, total, data.RenewalOffer)))
            check = new("uncheckable", Reason: "Check the request and subscription history in Partner Center.");
        return (total, data.RenewalOffer, check);
    }

    public static LicenseVerification ImmediateOutcome(string type, long? expected, LicenseSubscription? item,
        DateTimeOffset completed, DateTimeOffset sync)
    {
        var status = item?.Status?.Trim().ToLowerInvariant();
        // The inventory retains old deleted rows when Microsoft stops returning them.
        if (status == "deleted" && item!.LastSeenAt != sync) status = "not_returned";
        var matches = type switch
        {
            "cancel" => status == "deleted",
            "suspend" => status == "suspended",
            "reactivate" => status == "active",
            "change_quantity" => expected > 0 && item?.Quantity == expected && !LicenseRequestPolicy.IsNoLongerListed(status),
            _ => false
        };
        var observed = status switch
        {
            "not_returned" => "No longer listed",
            "deleted" => "Deleted",
            _ when type == "change_quantity" && item?.Quantity is int seats => $"{seats} seats",
            "active" => "Active",
            "suspended" => "Suspended",
            _ => "Unknown"
        };
        if (type == "cancel" && status == "not_returned")
            return new(sync >= completed.AddHours(26) ? "uncheckable" : "pending", sync, observed,
                "The subscription is missing from the list. Check for deletion in Partner Center.",
                ChecksAgain: sync >= completed.AddHours(26));
        var state = matches ? "confirmed" : sync - completed >= TimeSpan.FromHours(26) ? "differs" : "pending";
        return new(state, sync, observed, state switch
        {
            "confirmed" => "Partner Center reported the requested change.",
            "differs" => "Check the change in Partner Center.",
            _ => "The requested change has not appeared yet."
        }, expected);
    }

    // A scheduled instruction is never an outcome, even on an older row marked confirmed.
    private static bool MatchesOutcome(LicenseCommerceAction action, string? observed, long? total, RenewalOffer? offer) =>
        action.ActionType switch
        {
            "cancel" => observed == "Deleted",
            "suspend" => observed == "Suspended",
            "reactivate" => observed == "Active",
            "change_quantity" => observed == $"{total} seats" && (action.RenewalDate == null || offer != null),
            _ => false
        };

    // Requests outside the sync workflow still lock the action first. Suspension
    // can finish while a decision on one of those requests waits on another writer.
    // FOR SHARE blocks that status change until the request and its audit commit.
    private async Task<Customer> LockActiveCustomerAsync(Guid customerId, CancellationToken token)
    {
        var customer = await dbContext.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException();
        if (customer.Status != "active")
            throw new LicenseRequestRejectedException("Requests are unavailable for this customer.", isForbidden: true);
        return customer;
    }

    public async Task<LicenseCommerceActionSummary> CreateActionAsync(Guid customerId, CreateLicenseCommerceActionInput input,
        AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken)
    {
        if (input.AtRenewal != input.RenewalDate.HasValue || (input.AtRenewal && azure))
            throw new LicenseRequestRejectedException("Choose a license subscription and confirm its renewal date, or choose Now.");
        if (input.AtRenewal && string.Equals(input.ActionType?.Trim(), "cancel", StringComparison.OrdinalIgnoreCase)
            && (input.RequestedQuantity != null || input.RequestedSeatDelta != null))
            throw new LicenseRequestRejectedException("Remove the seat count before requesting cancellation.");
        input = LicenseRequestPolicy.Normalize(input);
        var reading = input.AssignedSeats != null || input.AssignedSeatsReadAt != null;
        if (reading)
        {
            if (!SeesAssignedSeats(actor))
                throw new LicenseRequestRejectedException("Only a partner administrator can enter assigned seats.", isForbidden: true);
            CheckReading(input.AssignedSeats, input.AssignedSeatsReadAt, (clock ?? TimeProvider.System).GetUtcNow());
            if (azure || input.ActionType != "change_quantity")
                throw new LicenseRequestRejectedException("Assigned seats can be entered for a seat reduction only.");
        }
        if (input.AtRenewal && input.ActionType is not ("change_quantity" or "cancel"))
            throw new LicenseRequestRejectedException("Choose a seat reduction or cancellation at renewal.");
        if (!actor.CanOpenAzure && input.ActionType is "azure_plan_create" or "azure_subscription_create")
            throw new LicenseRequestRejectedException("Azure is not enabled for your organisation.", isForbidden: true);
        var mode = await dbContext.Customers.Where(c => c.Id == customerId && c.Status == "active")
            .Select(c => c.LicensesCommerceMode).SingleOrDefaultAsync(cancellationToken)
            ?? throw new LicenseRequestRejectedException("Requests are unavailable for this customer.", isForbidden: true);

        PartnerCenterAzureEntitlement? target = null;
        string? subscriptionTitle = null;
        if (azure)
        {
            if (input.ActionType is not ("azure_plan_create" or "azure_subscription_create" or "suspend" or "reactivate" or "cancel"))
                throw new LicenseRequestRejectedException("Choose an Azure plan or subscription request.");
            LicenseRequestPolicy.ValidateRequest(mode, input);
            target = LicenseRequestPolicy.AzureTarget(input, await azureInventory.ReadAsync(customerId, cancellationToken));
        }
        else LicenseRequestPolicy.ValidateRequest(mode, input);

        // Keep potentially slow catalogue and Azure inventory reads outside the transaction.
        var buy = !azure && input.ActionType == "buy";
        var title = buy ? await offerChecker.CheckAsync(customerId, input, cancellationToken) : null;

        // Quotation conversion owns one transaction for all lines and their audit records.
        var shared = dbContext.Database.CurrentTransaction != null;
        if (shared && buy && title == null)
            throw new LicenseRequestRejectedException("The offer could not be verified. Check the catalogue and try again.");
        await using var tx = shared ? null : await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var customer = await LockActiveCustomerAsync(customerId, cancellationToken);
        if (customer.LicensesCommerceMode != mode)
            throw new LicenseRequestRejectedException("Request settings changed. Reload the page and try again.");

        RequestedChange? change = null;
        long? expectedTotal = null;
        RenewalOffer? renewalOffer = null;
        RenewalSnapshot? renewal = null;
        var confirmCancellation = false;
        // Stays unknown for a new total on a subscription without a seat count.
        bool? reduction = null;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (!azure && LicenseRequestPolicy.TargetsExistingSubscription(input.ActionType))
        {
            var rows = await LockSubscriptionsAsync(customerId, input.PartnerCenterSubscriptionId, actor.CanOpenAzure, cancellationToken);
            var subscription = rows.SingleOrDefault(s => s.PartnerCenterSubscriptionId == input.PartnerCenterSubscriptionId);
            LicenseRequestPolicy.EnsureAllowed(mode, input, subscription);
            if (input.ActionType == "change_quantity")
            {
                expectedTotal = input.RequestedQuantity ?? (long?)subscription!.Quantity + input.RequestedSeatDelta;
                reduction = input.AtRenewal || input.RequestedSeatDelta < 0 ? true
                    : input.RequestedSeatDelta > 0 ? false
                    : subscription!.Quantity is { } held ? expectedTotal < held : null;
            }
            if (!string.IsNullOrWhiteSpace(subscription!.FriendlyName)) subscriptionTitle = subscription.FriendlyName.Trim();
            if (await SubscriptionBlockAsync(customerId, subscription.PartnerCenterSubscriptionId, null, actor.IsPartnerUser, cancellationToken) is { } block)
                throw new LicenseRequestRejectedException(block);
            now = (clock ?? TimeProvider.System).GetUtcNow();
            change = RequestedChange.Capture(customer, subscription, input, expectedTotal, now);
            if (input.AtRenewal)
            {
                var check = CheckRenewal(subscription, customer.LicensesLastSyncSuccessAt, now, customer.PartnerCenterId, customer.TenantId);
                if (check.Issue != null) throw new LicenseRequestRejectedException(actor.IsPartnerUser ? check.Issue : CustomerRenewalIssue);
                if (!RequestedChange.Consistent(subscription, input.TargetOfferId, input.TargetSkuId, input.TermDuration, input.BillingPlan))
                    throw new LicenseRequestRejectedException("The offer or SKU changed. Remove the draft and add the subscription again.");
                if (input.ActionType == "change_quantity") renewalOffer = RenewalOffer.From(subscription);
                confirmCancellation = input.ActionType == "cancel" && subscription.AutoRenewEnabled == false;
                renewal = RenewalSnapshot.Read(subscription, input.ActionType == "cancel");
                RenewalRequestPolicy.Validate(input.ActionType, input.RequestedQuantity, input.RequestedSeatDelta,
                    subscription.Quantity ?? 0, input.RenewalDate, renewal, now, false);
            }
        }
        if (reading && reduction != true)
            throw new LicenseRequestRejectedException("Assigned seats can be entered for a seat reduction only.");
        var assigned = reading ? new AssignedSeatsEntry(input.AssignedSeats!.Value, input.AssignedSeatsReadAt!.Value.ToUniversalTime(),
            now, actor.UserId, await ActorNameAsync(actor, cancellationToken)) : null;
        var metadata = new RequestMetadata
        {
            SeatReduction = reduction,
            AssignedSeats = assigned,
            RequestedChange = change,
            CommerceMode = mode,
            ExpectedTotal = expectedTotal,
            RenewalOffer = renewalOffer,
            PartnerCreated = actor.IsPartnerUser,
            ProviderWritesEnabled = false,
            Note = "No Microsoft purchase or change was made.",
            ProductTitle = buy ? title ?? input.ProductTitle : subscriptionTitle,
            OfferChecked = buy ? title != null : null,
            TermDuration = azure ? null : input.TermDuration,
            BillingPlan = azure ? null : input.BillingPlan,
            AzureSubscription = target is not null
        };
        var status = LicenseRequestPolicy.InitialStatus(mode);
        if (status == "approved")
        {
            if (change != null) metadata.RequestedChange = change with { ApprovedAt = now };
            metadata.Decisions.Add(new("approve", now, null, "Customer self-service setting", false, null));
        }

        if (renewal != null) status = status == "approved" ? "renewal_approved" : "renewal_pending";
        var action = new LicenseCommerceAction
        {
            Id = Guid.NewGuid(), CustomerId = customerId, CreatedByUserId = actor.UserId,
            PartnerCenterSubscriptionId = target?.Id.ToString() ?? input.PartnerCenterSubscriptionId,
            ActionType = input.ActionType, Status = status,
            RenewalDate = renewal?.RenewalDate, RenewalSeats = renewal?.Seats, RenewalCommitmentStart = renewal?.CommitmentStart,
            RequestedQuantity = input.RequestedQuantity, RequestedSeatDelta = input.RequestedSeatDelta,
            TargetOfferId = azure ? null : input.TargetOfferId,
            TargetSkuId = azure ? null : input.TargetSkuId,
            TargetAzureSubscriptionName = target?.FriendlyName ??
                (input.ActionType == "azure_subscription_create" ? input.TargetAzureSubscriptionName : null),
            ConfirmationNote = input.ConfirmationNote,
            ProviderWriteAttempted = false,
            Metadata = JsonSerializer.Serialize(metadata, JsonSerializerOptions.Web),
            CreatedAt = now, UpdatedAt = now
        };

        // Save the request, recipient snapshot and event together. Only the worker sends mail.
        string[] recipients = [];
        if (!actor.IsPartnerUser && CustomerRoles.CanRequestLicenses(actor.Roles))
        {
            recipients = await dbContext.NotificationSettings.Where(s => s.Enabled)
                .Select(s => s.Recipients).SingleOrDefaultAsync(cancellationToken) ?? [];
            dbContext.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(recipients, action.Id, now, action.Id,
                renewal == null ? null : "renewal_request"));
        }
        var creator = await CreatorAsync(action, cancellationToken);
        dbContext.LicenseCommerceActions.Add(action);
        await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.created", "license_commerce_action", action.Id, "success", new
        {
            action.ActionType, action.Status, action.RenewalDate, action.PartnerCenterSubscriptionId, action.RequestedQuantity, action.RequestedSeatDelta,
            action.TargetOfferId, action.TargetSkuId, action.TargetAzureSubscriptionName, metadata.CommerceMode,
            metadata.ProductTitle, metadata.TermDuration, metadata.BillingPlan, metadata.AzureSubscription,
            notificationCount = recipients.Length, providerWriteAttempted = false,
            message = "No Microsoft purchase or change was made."
        }, cancellationToken);
        if (assigned != null)
            await WriteReadingAuditAsync(action, actor, assigned, null, expectedTotal, cancellationToken);
        if (renewal != null) await RenewalWorkflow.QueueAsync(dbContext, auditService, action, now, cancellationToken);
        var summary = ToSummary<LicenseCommerceActionSummary>(action, actor, creator, customer.AllowedModules, confirmCancellation: confirmCancellation);
        await AddSeatEvidenceAsync([(action, summary)], actor, cancellationToken);
        if (tx != null) await tx.CommitAsync(cancellationToken);
        return summary;
    }

    private Task<Creator?> CreatorAsync(LicenseCommerceAction action, CancellationToken token) =>
        dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
            .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).SingleOrDefaultAsync(token);

    public Task<IReadOnlyCollection<LicenseCommerceActionSummary>> ListActionsAsync(Guid customerId,
        AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken,
        (DateTimeOffset From, DateTimeOffset Until)? opened = null)
        => ReadActionsAsync(customerId, actor, azure, null, cancellationToken, opened);

    private async Task<(HashSet<Guid> Unconfirmed, HashSet<Guid> ConfirmCancellation, Dictionary<Guid, VisibleLicenseChange> Visible)>
        RequestChecksAsync(IEnumerable<LicenseCommerceAction> requests, AuthenticatedUserContext actor, CancellationToken token)
    {
        var visible = await VisibleChangesAsync(requests, actor, token);
        var open = requests.Where(a => a.Status is "renewal_pending" or "renewal_approved").ToDictionary(a => a.Id);
        if (open.Count == 0) return ([], [], visible);
        var ids = open.Keys.ToArray();
        var rows = await (from a in dbContext.LicenseCommerceActions.AsNoTracking()
                          join c in dbContext.Customers on a.CustomerId equals c.Id
                          where ids.Contains(a.Id)
                          select new
                          {
                              a.Id, c.LicensesLastSyncSuccessAt,
                              Item = dbContext.LicenseSubscriptions.FirstOrDefault(s => s.CustomerId == a.CustomerId &&
                                  s.PartnerCenterSubscriptionId == a.PartnerCenterSubscriptionId)
                          }).ToArrayAsync(token);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var unconfirmed = new HashSet<Guid>();
        var confirmCancellation = new HashSet<Guid>();
        foreach (var row in rows)
        {
            var action = open[row.Id];
            // Project the same result between hourly runs. Sync and the job persist the first difference.
            action.RenewalReviewReason ??= RenewalWorkflow.Difference(action, row.Item, row.LicensesLastSyncSuccessAt, now);
            if (action.RenewalReviewReason != null) action.RenewalReviewAt ??= now;
            else if (!RenewalWorkflow.Fresh(row.LicensesLastSyncSuccessAt, now) || RenewalSnapshot.Read(row.Item, action.ActionType == "cancel") == null)
                unconfirmed.Add(action.Id);
            else if (action.ActionType == "cancel" && row.Item?.AutoRenewEnabled == false)
                confirmCancellation.Add(action.Id);
        }
        return (unconfirmed, confirmCancellation, visible);
    }

    private async Task<IReadOnlyCollection<LicenseCommerceActionSummary>> ReadActionsAsync(Guid customerId,
        AuthenticatedUserContext actor, bool azure, Guid[]? ids, CancellationToken cancellationToken,
        (DateTimeOffset From, DateTimeOffset Until)? opened = null)
    {
        var requests = dbContext.LicenseCommerceActions.AsNoTracking().Where(a => a.CustomerId == customerId);
        if (ids != null) requests = requests.Where(a => ids.Contains(a.Id));
        if (opened is { } range) requests = requests.Where(a => a.CreatedAt >= range.From && a.CreatedAt < range.Until);
        requests = LicenseRequestPolicy.VisibleRequests(requests, actor.CanOpenAzure, azure);
        var subscriptions = LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions, actor.CanOpenAzure);
        var rows = await requests.OrderByDescending(a => a.UpdatedAt).ThenBy(a => a.Id)
            .Select(action => new
            {
                action,
                Customer = dbContext.Customers.Where(c => c.Id == action.CustomerId)
                    .Select(c => new { c.LicensesLastSyncSuccessAt, c.AllowedModules }).Single(),
                title = subscriptions.Where(s => s.CustomerId == action.CustomerId &&
                    s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                creator = dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
                    .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        var checks = await RequestChecksAsync(rows.Select(r => r.action), actor, cancellationToken);
        var summaries = rows.Select(row => ToSummary<LicenseCommerceActionSummary>(row.action, actor, row.creator, row.Customer.AllowedModules, row.title,
            !checks.Unconfirmed.Contains(row.action.Id), row.Customer.LicensesLastSyncSuccessAt, checks.ConfirmCancellation.Contains(row.action.Id),
            checks.Visible.GetValueOrDefault(row.action.Id))).ToArray();
        await AddSeatEvidenceAsync(rows.Select(r => r.action).Zip(summaries), actor, cancellationToken);
        return summaries;
    }

    public async Task<PartnerRequestList> ListPartnerRequestsAsync(AuthenticatedUserContext actor, Guid? requestId,
        CancellationToken cancellationToken)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor))
            throw new LicenseRequestRejectedException("Only a partner administrator can view all requests.", isForbidden: true);

        const int limit = 500;
        string[] finished = ["executed", "rejected", "cancelled", "failed"];
        var active = from action in dbContext.LicenseCommerceActions.AsNoTracking()
                     join customer in dbContext.Customers on action.CustomerId equals customer.Id
                     where customer.Status == "active"
                     select new { action, customer.Name, customer.LicensesLastSyncSuccessAt, customer.AllowedModules };
        // Keep the limit in SQL. One extra finished row detects truncation, even for an older direct link.
        var recent = active.Where(r => finished.Contains(r.action.Status))
            .OrderByDescending(r => r.action.UpdatedAt).ThenBy(r => r.action.Id)
            .Select(r => r.action.Id).Take(limit + 1);
        var rows = await active.Where(r => !finished.Contains(r.action.Status) || recent.Contains(r.action.Id) || r.action.Id == requestId)
            .OrderByDescending(r => r.action.UpdatedAt).ThenBy(r => r.action.Id)
            .Select(r => new
            {
                r.action, r.Name, r.AllowedModules, Sync = r.LicensesLastSyncSuccessAt,
                title = dbContext.LicenseSubscriptions.Where(s => s.CustomerId == r.action.CustomerId &&
                    s.PartnerCenterSubscriptionId == r.action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                creator = dbContext.Users.Where(u => u.Id == r.action.CreatedByUserId)
                    .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
            }).ToListAsync(cancellationToken);

        var checks = await RequestChecksAsync(rows.Select(r => r.action), actor, cancellationToken);
        var items = new List<PartnerRequestSummary>();
        var included = new List<(LicenseCommerceAction, LicenseCommerceActionSummary)>();
        var finishedCount = 0;
        foreach (var row in rows)
        {
            if (finished.Contains(row.action.Status) && ++finishedCount > limit && row.action.Id != requestId) continue;
            var item = ToSummary<PartnerRequestSummary>(row.action, actor, row.creator, row.AllowedModules, row.title,
                !checks.Unconfirmed.Contains(row.action.Id), row.Sync, checks.ConfirmCancellation.Contains(row.action.Id),
                checks.Visible.GetValueOrDefault(row.action.Id));
            item.CustomerName = row.Name;
            items.Add(item);
            included.Add((row.action, item));
        }
        await AddSeatEvidenceAsync(included, actor, cancellationToken);
        return new(items, limit, finishedCount > limit);
    }

    public async Task<LicenseCommerceActionSummary?> ChangeActionAsync(Guid customerId, Guid actionId,
        AuthenticatedUserContext actor, bool azure, string decision, string? note, CancellationToken cancellationToken, DateTimeOffset? hintReadAt = null,
        DateTimeOffset? expectedUpdatedAt = null)
    {
        // Remember the version before waiting. A competing completion, approval or
        // reopen must not turn a stale command into another valid transition.
        var before = await LicenseRequestPolicy.VisibleRequests(dbContext.LicenseCommerceActions, actor.CanOpenAzure, azure)
            .Where(a => a.CustomerId == customerId && a.Id == actionId)
            .Select(a => new
            {
                a.Status, a.UpdatedAt, a.ActionType,
                CustomerFirst = a.Status == "renewal_pending" || a.Status == "renewal_approved" ||
                    a.Metadata != null && EF.Functions.JsonExists(a.Metadata, "requestedChange")
            }).SingleOrDefaultAsync(cancellationToken) ?? throw new KeyNotFoundException();
        // Read storage before taking locks. Validate the locked request against this
        // catalogue only if it is still the active version for the customer.
        var offers = decision == "reopen" && before is { ActionType: "buy", Status: "executed" } && LicenseRequestPolicy.IsAdmin(actor)
            ? await offerChecker.LoadAsync(customerId, cancellationToken) : null;
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var customer = before.CustomerFirst || decision == "reopen" ? await LockActiveCustomerAsync(customerId, cancellationToken) : null;
        var locked = dbContext.LicenseCommerceActions.FromSql($"""
            SELECT * FROM license_commerce_actions WHERE customer_id = {customerId} AND id = {actionId} FOR UPDATE
            """);
        locked = LicenseRequestPolicy.VisibleRequests(locked, actor.CanOpenAzure, azure);
        var action = await locked.SingleOrDefaultAsync(cancellationToken) ?? throw new KeyNotFoundException();
        customer ??= await LockActiveCustomerAsync(customerId, cancellationToken);
        if (before.Status != action.Status || before.UpdatedAt != action.UpdatedAt ||
            expectedUpdatedAt is { } expected && expected.UtcTicks / 10 != action.UpdatedAt.UtcTicks / 10)
            throw new RequestConflictException(action.Status);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (decision == "complete" && hintReadAt is { } seen)
        {
            var evidence = (await EvidenceForAsync([action], cancellationToken)).SingleOrDefault();
            if (!LicenseRequestPolicy.IsAdmin(actor) || evidence?.Data.RequestedChange?.MatchedSince is not { } first ||
                seen < first || !RenewalWorkflow.Fresh(seen, now) ||
                evidence.Evaluate(now, evidence.Customer.LicensesLastSyncSuccessAt).Hint is not { } hint || seen > hint.ReadAt)
                throw new RequestConflictException(action.Status);
        }
        var confirmCancellation = false;
        if (action.Status is "renewal_pending" or "renewal_approved")
        {
            var sync = await dbContext.Customers.Where(c => c.Id == customerId)
                .Select(c => c.LicensesLastSyncSuccessAt).SingleAsync(cancellationToken);
            var item = await dbContext.LicenseSubscriptions.AsNoTracking().SingleOrDefaultAsync(s =>
                s.CustomerId == customerId && s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId, cancellationToken);
            await RenewalWorkflow.ReviewAsync(action, RenewalWorkflow.Difference(action, item, sync, now), now, auditService, cancellationToken);
            if (decision is "approve" or "complete" && action.RenewalReviewAt == null &&
                (!RenewalWorkflow.Fresh(sync, now) || RenewalSnapshot.Read(item, action.ActionType == "cancel") == null))
                throw new LicenseRequestRejectedException("Sync licenses to confirm the renewal details before continuing.");
            confirmCancellation = action.ActionType == "cancel" && item?.AutoRenewEnabled == false && action.RenewalReviewAt == null;
            if (decision == "complete" && confirmCancellation && string.IsNullOrWhiteSpace(note))
                throw new LicenseRequestRejectedException("Confirm in a note that the end of term is set to Cancel in Partner Center.");
            // Keep the review that was just found, although the decision is refused.
            if (action.RenewalReviewAt != null && (decision == "approve" || (decision == "complete" && string.IsNullOrWhiteSpace(note))))
            {
                await tx.CommitAsync(cancellationToken);
                if (decision == "approve") throw new LicenseRequestRejectedException("This renewal needs review. Check the subscription in Partner Center.");
            }
        }
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var metadata = RequestMetadata.ForDisplay(action.Metadata);
        var recovery = metadata.Unreadable || action.Status == "executing";
        if (recovery)
        {
            if (decision != "cancel" || !LicenseRequestPolicy.IsAdmin(actor))
                throw new RequestConflictException(action.Status, "Check the original request in Partner Center. A partner administrator can withdraw an open request in Orders.");
            var module = RecoveryModule(action, metadata);
            // Do not lose the database's Azure classification if even the marker could not be read.
            if (metadata.Unreadable && module == "licenses" &&
                await LicenseRequestPolicy.AzureRequests(dbContext.LicenseCommerceActions).AnyAsync(a => a.Id == actionId, cancellationToken))
                throw new RequestConflictException(action.Status, "The Azure request details could not be read. Check the original request.");
            if (!customer.AllowedModules.Contains(module))
                throw new LicenseRequestRejectedException("This service is off for the customer. Check the customer settings.", true);
            if (metadata.Unreadable)
                metadata = new() { OriginalMetadata = action.Metadata, AzureSubscription = metadata.AzureSubscription };
        }
        var next = LicenseRequestPolicy.NextStatus(action, actor, decision, note, metadata.AzureSubscription);
        var reopening = decision == "reopen";
        if (reopening)
        {
            void CheckWindow()
            {
                now = (clock ?? TimeProvider.System).GetUtcNow();
                if (LicenseRequestPolicy.ReopenBlock(action, now, metadata.AzureSubscription, metadata.Verification?.State == "confirmed", metadata.ExpectedTotal) is { } issue)
                    throw new RequestConflictException(action.Status, issue);
            }
            CheckWindow();
            var item = await CheckReopenAsync(customer, action, metadata, offers, cancellationToken);
            CheckWindow();
            confirmCancellation = action.ActionType == "cancel" && item?.AutoRenewEnabled == false && action.RenewalReviewAt == null;
        }
        var couldNotComplete = decision == "reject" && action.Status is "approved" or "renewal_approved";
        if (couldNotComplete && !customer.AllowedModules.Contains("licenses"))
            throw new LicenseRequestRejectedException("Licenses is off for this customer. Check the customer settings.", true);
        if (next is null)
        {
            dbContext.LicenseCommerceActions.Remove(action);
            // Preserve the local fields after cascade deletion. Never copy provider_response_raw.
            await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.deleted", "license_commerce_action", actionId, "success", new
            {
                action.Id, action.CustomerId, action.CreatedByUserId, action.ActionType, action.Status, action.RenewalDate,
                action.PartnerCenterSubscriptionId, action.TargetAzureSubscriptionName, action.TargetOfferId, action.TargetSkuId,
                action.RequestedQuantity, action.RequestedSeatDelta, action.ConfirmationNote, action.FailureReason,
                action.ProviderWriteAttempted, action.CreatedAt, action.UpdatedAt, action.ExecutedAt, metadata
            }, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return null;
        }

        // An older request proves its direction only through the starting count that a decision may clear below.
        if (IsSeatReduction(action, metadata)) metadata.SeatReduction = true;
        if (decision == "approve" && metadata.RequestedChange != null)
        {
            var evidence = (await EvidenceForAsync([action], cancellationToken)).SingleOrDefault();
            metadata.RequestedChange = evidence != null &&
                evidence.Evaluate(now, evidence.Customer.LicensesLastSyncSuccessAt).Change is { } change
                ? change with { ApprovedAt = now } : null;
        }
        var previous = action.Status;
        var name = await dbContext.Users.Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var previousCompletion = reopening ? metadata.Decisions.LastOrDefault(d => d.DecisionType == "complete" &&
            d.At.UtcTicks / 10 == action.ExecutedAt?.UtcTicks / 10) : null;
        var entry = new Decision(decision, now, actor.UserId, name, actor.IsPartnerUser, note)
        {
            PreviousExecutedAt = reopening ? action.ExecutedAt : null,
            PreviousVerification = reopening ? metadata.Verification : null,
            CouldNotComplete = couldNotComplete
        };
        metadata.Decisions.Add(entry);
        if (reopening)
        {
            action.ExecutedAt = null;
            metadata.Verification = null;
            metadata.AttemptedAt = null;
            metadata.RequestedChange = null;
        }
        action.Metadata = JsonSerializer.Serialize(metadata, JsonSerializerOptions.Web);
        action.Status = next;
        action.UpdatedAt = now;
        if (next == "executed") action.ExecutedAt = now;
        var creator = await CreatorAsync(action, cancellationToken);
        var customerMailQueued = false;
        if (!reopening && next is ("approved" or "renewal_approved" or "rejected" or "executed") && !metadata.PartnerCreated && creator?.CustomerId == customerId)
        {
            var address = await dbContext.PortalRecipients()
                .Where(u => u.Id == action.CreatedByUserId && u.CustomerId == customerId &&
                    dbContext.NotificationSettings.Any(s => s.CustomerEnabled))
                .Select(u => u.ContactEmail).SingleOrDefaultAsync(cancellationToken);
            if (NotificationAddress.IsValid(address))
            {
                dbContext.NotificationOutbox.Add(new NotificationDelivery
                {
                    BatchId = Guid.NewGuid(), RequestId = actionId, Recipient = address!,
                    Kind = action.RenewalDate == null ? null : "renewal_decision",
                    Status = action.RenewalDate == null ? "waiting" : "typed_waiting",
                    Decision = next switch { "executed" => "completed", "renewal_approved" => "approved", _ => next }, CreatedAt = now, UpdatedAt = now, DueAt = now
                });
                customerMailQueued = true;
            }
        }
        var detail = new
        {
            previous, decision, action.RenewalDate, status = next, note, customerMailQueued,
            couldNotComplete, previousExecutedAt = entry.PreviousExecutedAt,
            previousCompletedByUserId = previousCompletion?.UserId,
            previousVerificationState = entry.PreviousVerification?.State,
            previousVerificationReadAt = entry.PreviousVerification?.ReadAt,
            originalMetadata = recovery ? metadata.OriginalMetadata : null, providerWriteAttempted = false
        };
        switch (next)
        {
            case "renewal_approved" when reopening:
            case "approved" when reopening:
                await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.reopened", "license_commerce_action", actionId, "success", detail, cancellationToken);
                break;
            case "renewal_approved":
            case "approved":
                await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.approved", "license_commerce_action", actionId, "success", detail, cancellationToken);
                break;
            case "rejected":
                await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.rejected", "license_commerce_action", actionId, "success", detail, cancellationToken);
                break;
            case "executed":
                await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.completed", "license_commerce_action", actionId, "success", detail, cancellationToken);
                break;
            case "cancelled":
                await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.withdrawn", "license_commerce_action", actionId, "success", detail, cancellationToken);
                break;
            default: throw new InvalidOperationException();
        }
        var title = await LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions, actor.CanOpenAzure)
            .Where(s => s.CustomerId == customerId && s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId)
            .Select(s => s.FriendlyName).FirstOrDefaultAsync(cancellationToken);
        var summary = ToSummary<LicenseCommerceActionSummary>(action, actor, creator, customer.AllowedModules, title, confirmCancellation: confirmCancellation);
        await AddSeatEvidenceAsync([(action, summary)], actor, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return summary;
    }

    // A request can advance before a delivery is claimed. Only read the matching partner entry.
    public static (string? Product, string? Note, bool CouldNotComplete) DecisionMailDetails(string? metadata, string decision, DateTimeOffset? sentFor = null)
    {
        var data = RequestMetadata.ForDisplay(metadata);
        var command = decision switch { "approved" => "approve", "rejected" => "reject", "completed" => "complete", _ => null };
        var entry = data.Decisions.LastOrDefault(d => d.Partner && d.DecisionType == command &&
            (sentFor == null || d.At.UtcTicks / 10 == sentFor.Value.UtcTicks / 10));
        return (data.ProductTitle, entry?.Note, entry?.CouldNotComplete == true);
    }

    private static string RecoveryModule(LicenseCommerceAction action, RequestMetadata metadata) =>
        action.ActionType switch
        {
            "azure_plan_create" or "azure_subscription_create" => "azure",
            "cancel" or "suspend" or "reactivate" when metadata.AzureSubscription => "azure",
            _ => "licenses"
        };

    private T ToSummary<T>(LicenseCommerceAction item, AuthenticatedUserContext actor, Creator? creator, string[] allowedModules,
        string? subscriptionTitle = null,
        bool confirmed = true, DateTimeOffset? sync = null, bool confirmCancellation = false, VisibleLicenseChange? visible = null)
        where T : LicenseCommerceActionSummary, new()
    {
        var metadata = RequestMetadata.ForDisplay(item.Metadata);
        var latest = metadata.Decisions.LastOrDefault();
        var title = string.IsNullOrWhiteSpace(metadata.ProductTitle) ? null : metadata.ProductTitle.Trim();
        if (title is null && !metadata.AzureSubscription &&
            item.ActionType is "change_quantity" or "suspend" or "reactivate" or "cancel")
            title = string.IsNullOrWhiteSpace(subscriptionTitle) ? null : subscriptionTitle.Trim();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var renewal = RenewalWorkflow.Summary(item, now, confirmed);
        if (renewal != null && confirmCancellation && item.Status == "renewal_approved" && LicenseRequestPolicy.IsAdmin(actor))
            renewal = renewal with { ConfirmCancellation = true };
        LicenseVerification? check = null;
        if (item.Status == "executed" && !metadata.AzureSubscription && LicenseRequestPolicy.TargetsExistingSubscription(item.ActionType))
        {
            var (expected, _, stored) = VerificationData(item, now, metadata);
            check = stored ?? new("pending", ExpectedTotal: expected);
            if (check is { State: "pending", MatchesAtLastCheck: true } && item.RenewalDate <= DateOnly.FromDateTime(now.UtcDateTime))
                check = check with { WaitingForSync = true, Reason = "Waiting for the next license sync." };
            else if (check.State == "pending" && (!RenewalWorkflow.Fresh(sync, now) || sync <= item.ExecutedAt))
                check = check with { WaitingForSync = true };
        }
        var approved = item.Status is "approved" or "renewal_approved";
        var licensesEnabled = allowedModules.Contains("licenses");
        var recovery = metadata.Unreadable || item.Status == "executing";
        var reject = !recovery && (!approved || licensesEnabled) && LicenseRequestPolicy.CanChange(item, actor, "reject", metadata.AzureSubscription);
        var hideCreator = !actor.IsPartnerUser && creator is not null && creator.CustomerId != item.CustomerId;
        return new()
        {
            CanReopen = !recovery && licensesEnabled && LicenseRequestPolicy.IsAdmin(actor) &&
                LicenseRequestPolicy.ReopenBlock(item, now, metadata.AzureSubscription, metadata.Verification?.State == "confirmed", metadata.ExpectedTotal) == null,
            CouldNotComplete = item.Status == "rejected" && latest?.CouldNotComplete == true,
            ExpectedTotal = LicenseRequestPolicy.IsAdmin(actor) && approved && item.RequestedSeatDelta != null
                ? metadata.ExpectedTotal : null,
            Reopened = approved && latest?.DecisionType == "reopen",
            CanReportIncomplete = approved && reject,
            AlreadyVisible = visible,
            Verification = LicenseRequestPolicy.IsAdmin(actor) ? check : null,
            ConfirmedByMicrosoft = !actor.IsPartnerUser && check?.State == "confirmed" ? true : null,
            Renewal = renewal,
            Id = item.Id, CustomerId = item.CustomerId, ActionType = item.ActionType, Status = item.Status,
            PartnerCenterSubscriptionId = item.PartnerCenterSubscriptionId,
            RequestedQuantity = item.RequestedQuantity, RequestedSeatDelta = item.RequestedSeatDelta,
            TargetOfferId = item.TargetOfferId, TargetSkuId = item.TargetSkuId,
            TargetAzureSubscriptionName = item.TargetAzureSubscriptionName, AzureSubscription = metadata.AzureSubscription,
            ConfirmationNote = item.ConfirmationNote, FailureReason = item.FailureReason,
            ProviderWriteAttempted = item.ProviderWriteAttempted,
            CreatedByDisplayName = hideCreator ? "Your partner" : creator?.Name,
            CreatedByEmail = hideCreator ? null : creator?.Email,
            CreatedAt = item.CreatedAt, UpdatedAt = item.UpdatedAt, ExecutedAt = item.ExecutedAt,
            OfferChecked = actor.IsPartnerUser ? metadata.OfferChecked : null,
            ProductTitle = title,
            TermDuration = metadata.TermDuration, BillingPlan = metadata.BillingPlan,
            DecidedAt = latest?.At, DecisionNote = latest?.Note,
            DecidedByDisplayName = !actor.IsPartnerUser && latest?.Partner == true ? "Your partner" : latest?.DisplayName,
            CanCancel = (!recovery || LicenseRequestPolicy.IsAdmin(actor) && allowedModules.Contains(RecoveryModule(item, metadata))) &&
                LicenseRequestPolicy.CanChange(item, actor, "cancel", metadata.AzureSubscription),
            // Older clients assume canDecide also offers approval outside renewal review.
            CanDecide = reject && (!approved || item.RenewalReviewReason != null),
            CanComplete = !recovery && renewal?.State != "unconfirmed" && LicenseRequestPolicy.CanChange(item, actor, "complete"),
            CanDelete = !recovery && LicenseRequestPolicy.CanChange(item, actor, "delete")
        };
    }
}
