using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    private sealed record Decision(string DecisionType, DateTimeOffset At, Guid? UserId, string DisplayName, bool Partner, string? Note);
    private sealed record Creator(string Name, string Email, Guid? CustomerId);

    private sealed class RequestMetadata
    {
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
        public List<Decision> Decisions { get; init; } = [];

        // Preserve other fields on pre-workflow rows.
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; init; }

        public static RequestMetadata Read(string? metadata) =>
            metadata is null ? new() : JsonSerializer.Deserialize<RequestMetadata>(metadata, JsonSerializerOptions.Web) ?? new();
    }

    // Existing requests lock the action first. Suspension only locks the customer
    // (FOR NO KEY UPDATE), so it can finish while a decision waits on another writer.
    // FOR SHARE blocks that status change until the request and its audit commit.
    private async Task<string> LockActiveCustomerAsync(Guid customerId, CancellationToken token)
    {
        var customer = await dbContext.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException();
        if (customer.Status != "active")
            throw new LicenseRequestRejectedException("Requests are unavailable for this customer.", isForbidden: true);
        return customer.LicensesCommerceMode;
    }

    public async Task<LicenseCommerceActionSummary> CreateActionAsync(Guid customerId, CreateLicenseCommerceActionInput input,
        AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken)
    {
        input = LicenseRequestPolicy.Normalize(input);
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
        else
        {
            var subscription = input.PartnerCenterSubscriptionId is null ? null :
                await LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions, actor.CanOpenAzure).AsNoTracking().FirstOrDefaultAsync(
                    item => item.CustomerId == customerId && item.PartnerCenterSubscriptionId == input.PartnerCenterSubscriptionId,
                    cancellationToken);
            LicenseRequestPolicy.EnsureAllowed(mode, input, subscription);
            if (!string.IsNullOrWhiteSpace(subscription?.FriendlyName)) subscriptionTitle = subscription.FriendlyName.Trim();
        }

        // Keep potentially slow catalogue and Azure inventory reads outside the transaction.
        var buy = !azure && input.ActionType == "buy";
        var title = buy ? await offerChecker.CheckAsync(customerId, input, cancellationToken) : null;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (await LockActiveCustomerAsync(customerId, cancellationToken) != mode)
            throw new LicenseRequestRejectedException("Request settings changed. Reload the page and try again.");

        var now = DateTimeOffset.UtcNow;
        var metadata = new RequestMetadata
        {
            CommerceMode = mode,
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
            metadata.Decisions.Add(new("approve", now, null, "Customer self-service setting", false, null));

        var action = new LicenseCommerceAction
        {
            Id = Guid.NewGuid(), CustomerId = customerId, CreatedByUserId = actor.UserId,
            PartnerCenterSubscriptionId = target?.Id.ToString() ?? input.PartnerCenterSubscriptionId,
            ActionType = input.ActionType, Status = status,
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
            dbContext.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(recipients, action.Id, now, action.Id));
        }
        var creator = await CreatorAsync(action, cancellationToken);
        dbContext.LicenseCommerceActions.Add(action);
        await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.created", "license_commerce_action", action.Id, "success", new
        {
            action.ActionType, action.Status, action.PartnerCenterSubscriptionId, action.RequestedQuantity, action.RequestedSeatDelta,
            action.TargetOfferId, action.TargetSkuId, action.TargetAzureSubscriptionName, metadata.CommerceMode,
            metadata.ProductTitle, metadata.TermDuration, metadata.BillingPlan, metadata.AzureSubscription,
            notificationCount = recipients.Length, providerWriteAttempted = false,
            message = "No Microsoft purchase or change was made."
        }, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return ToSummary(action, actor, creator);
    }

    private Task<Creator?> CreatorAsync(LicenseCommerceAction action, CancellationToken token) =>
        dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
            .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).SingleOrDefaultAsync(token);

    public Task<IReadOnlyCollection<LicenseCommerceActionSummary>> ListActionsAsync(Guid customerId,
        AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken)
        => ReadActionsAsync(customerId, actor, azure, null, cancellationToken);

    private async Task<IReadOnlyCollection<LicenseCommerceActionSummary>> ReadActionsAsync(Guid customerId,
        AuthenticatedUserContext actor, bool azure, Guid[]? ids, CancellationToken cancellationToken)
    {
        var requests = dbContext.LicenseCommerceActions.AsNoTracking().Where(a => a.CustomerId == customerId);
        if (ids != null) requests = requests.Where(a => ids.Contains(a.Id));
        requests = LicenseRequestPolicy.VisibleRequests(requests, actor.CanOpenAzure, azure);
        var subscriptions = LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions, actor.CanOpenAzure);
        var rows = await requests.OrderByDescending(a => a.UpdatedAt).ThenBy(a => a.Id)
            .Select(action => new
            {
                action,
                title = subscriptions.Where(s => s.CustomerId == action.CustomerId &&
                    s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                creator = dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
                    .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        return rows.Select(row => ToSummary<LicenseCommerceActionSummary>(row.action, actor, row.creator, row.title)).ToArray();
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
                     select new { action, customer.Name };
        // Keep the limit in SQL. One extra finished row detects truncation, even for an older direct link.
        var recent = active.Where(r => finished.Contains(r.action.Status))
            .OrderByDescending(r => r.action.UpdatedAt).ThenBy(r => r.action.Id)
            .Select(r => r.action.Id).Take(limit + 1);
        var rows = await active.Where(r => !finished.Contains(r.action.Status) || recent.Contains(r.action.Id) || r.action.Id == requestId)
            .OrderByDescending(r => r.action.UpdatedAt).ThenBy(r => r.action.Id)
            .Select(r => new
            {
                r.action, r.Name,
                title = dbContext.LicenseSubscriptions.Where(s => s.CustomerId == r.action.CustomerId &&
                    s.PartnerCenterSubscriptionId == r.action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                creator = dbContext.Users.Where(u => u.Id == r.action.CreatedByUserId)
                    .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
            }).ToListAsync(cancellationToken);

        var items = new List<PartnerRequestSummary>();
        var finishedCount = 0;
        foreach (var row in rows)
        {
            if (finished.Contains(row.action.Status) && ++finishedCount > limit && row.action.Id != requestId) continue;
            var item = ToSummary<PartnerRequestSummary>(row.action, actor, row.creator, row.title);
            item.CustomerName = row.Name;
            items.Add(item);
        }
        return new(items, limit, finishedCount > limit);
    }

    public async Task<LicenseCommerceActionSummary?> ChangeActionAsync(Guid customerId, Guid actionId,
        AuthenticatedUserContext actor, bool azure, string decision, string? note, CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var locked = dbContext.LicenseCommerceActions.FromSql($"""
            SELECT * FROM license_commerce_actions WHERE customer_id = {customerId} AND id = {actionId} FOR UPDATE
            """);
        locked = LicenseRequestPolicy.VisibleRequests(locked, actor.CanOpenAzure, azure);
        var action = await locked.SingleOrDefaultAsync(cancellationToken) ?? throw new KeyNotFoundException();
        await LockActiveCustomerAsync(customerId, cancellationToken);
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var next = LicenseRequestPolicy.NextStatus(action, actor, decision, note);
        var metadata = RequestMetadata.Read(action.Metadata);
        if (next is null)
        {
            dbContext.LicenseCommerceActions.Remove(action);
            // Preserve the local fields after cascade deletion. Never copy provider_response_raw.
            await auditService.WriteAsync(customerId, actor.UserId, "licenses.commerce_action.deleted", "license_commerce_action", actionId, "success", new
            {
                action.Id, action.CustomerId, action.CreatedByUserId, action.ActionType, action.Status,
                action.PartnerCenterSubscriptionId, action.TargetAzureSubscriptionName, action.TargetOfferId, action.TargetSkuId,
                action.RequestedQuantity, action.RequestedSeatDelta, action.ConfirmationNote, action.FailureReason,
                action.ProviderWriteAttempted, action.CreatedAt, action.UpdatedAt, action.ExecutedAt, metadata
            }, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return null;
        }

        var previous = action.Status;
        var name = await dbContext.Users.Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        metadata.Decisions.Add(new(decision, now, actor.UserId, name, actor.IsPartnerUser, note));
        action.Metadata = JsonSerializer.Serialize(metadata, JsonSerializerOptions.Web);
        action.Status = next;
        action.UpdatedAt = now;
        if (next == "executed") action.ExecutedAt = now;
        var creator = await CreatorAsync(action, cancellationToken);
        var customerMailQueued = false;
        if (next is ("approved" or "rejected" or "executed") && !metadata.PartnerCreated && creator?.CustomerId == customerId)
        {
            var guests = dbContext.GuestUsers();
            var address = await dbContext.Users
                .Where(u => u.Id == action.CreatedByUserId && u.CustomerId == customerId &&
                    (u.GuestSuspendedAt == null || !guests.Any(g => g.Id == u.Id)) &&
                    dbContext.NotificationSettings.Any(s => s.CustomerEnabled))
                .Select(u => u.ContactEmail).SingleOrDefaultAsync(cancellationToken);
            if (NotificationAddress.IsValid(address))
            {
                dbContext.NotificationOutbox.Add(new NotificationDelivery
                {
                    BatchId = Guid.NewGuid(), RequestId = actionId, Recipient = address!,
                    Decision = next == "executed" ? "completed" : next, CreatedAt = now, UpdatedAt = now, DueAt = now
                });
                customerMailQueued = true;
            }
        }
        var detail = new { previous, decision, status = next, note, customerMailQueued, providerWriteAttempted = false };
        switch (next)
        {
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
        await tx.CommitAsync(cancellationToken);
        return ToSummary<LicenseCommerceActionSummary>(action, actor, creator, title);
    }

    // A request can advance before a delivery is claimed. Only read the matching partner entry.
    public static (string? Product, string? Note) DecisionMailDetails(string? metadata, string decision)
    {
        var data = RequestMetadata.Read(metadata);
        var command = decision switch { "approved" => "approve", "rejected" => "reject", "completed" => "complete", _ => null };
        return (data.ProductTitle, data.Decisions.FirstOrDefault(d => d.Partner && d.DecisionType == command)?.Note);
    }

    private static LicenseCommerceActionSummary ToSummary(LicenseCommerceAction item, AuthenticatedUserContext actor, Creator? creator) =>
        ToSummary<LicenseCommerceActionSummary>(item, actor, creator);

    private static T ToSummary<T>(LicenseCommerceAction item, AuthenticatedUserContext actor, Creator? creator, string? subscriptionTitle = null)
        where T : LicenseCommerceActionSummary, new()
    {
        var metadata = RequestMetadata.Read(item.Metadata);
        var latest = metadata.Decisions.LastOrDefault();
        var title = string.IsNullOrWhiteSpace(metadata.ProductTitle) ? null : metadata.ProductTitle.Trim();
        if (title is null && !metadata.AzureSubscription &&
            item.ActionType is "change_quantity" or "suspend" or "reactivate" or "cancel")
            title = string.IsNullOrWhiteSpace(subscriptionTitle) ? null : subscriptionTitle.Trim();
        var hideCreator = !actor.IsPartnerUser && creator is not null && creator.CustomerId != item.CustomerId;
        return new()
        {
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
            CanCancel = LicenseRequestPolicy.CanChange(item, actor, "cancel"),
            CanDecide = LicenseRequestPolicy.CanChange(item, actor, "approve"),
            CanComplete = LicenseRequestPolicy.CanChange(item, actor, "complete"),
            CanDelete = LicenseRequestPolicy.CanChange(item, actor, "delete")
        };
    }
}
