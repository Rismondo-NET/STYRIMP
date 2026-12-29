namespace Platform.Core.Services;

public enum ActivityAudience { Customer, Partner, Administrator }

public sealed record ActivityAction(string Area, ActivityAudience Audience, string Message, string? Destination = null);

public static class ActivityActions
{
    // What the partner does to the customer's account and settings stays with the partner.
    // Only explicitly customer-visible actions can appear in the portal. Never use stored
    // action names, target types or detail JSON as a fallback for display text.
    public static readonly ActivityAction Unknown = new("other", ActivityAudience.Partner, "An event was recorded.");

    public static readonly IReadOnlyDictionary<string, ActivityAction> All = new Dictionary<string, ActivityAction>(StringComparer.Ordinal)
    {
        ["flytimp.linked"] = new("customers", ActivityAudience.Partner, "Linked FLYTIMP."),
        ["flytimp.credential.replaced"] = new("customers", ActivityAudience.Partner, "Replaced the FLYTIMP credential."),
        ["flytimp.visibility"] = new("customers", ActivityAudience.Partner, "Changed software reporting visibility."),
        ["flytimp.unlinked"] = new("customers", ActivityAudience.Partner, "Unlinked FLYTIMP."),
        ["customer.created"] = new("customers", ActivityAudience.Partner, "Added the customer account.", "overview"),
        ["customer.verified"] = new("customers", ActivityAudience.Partner, "Verified the customer relationship.", "overview"),
        ["customer.suspended"] = new("customers", ActivityAudience.Partner, "Suspended the customer account.", "overview"),
        ["customer.reactivated"] = new("customers", ActivityAudience.Partner, "Reactivated the customer account.", "overview"),
        ["customer.allowed_modules.updated"] = new("customers", ActivityAudience.Partner, "Changed access to services.", "overview"),
        ["customer.disabled_modules.changed"] = new("customers", ActivityAudience.Partner, "Changed which modules the customer’s users can open.", "overview"),
        ["attention.silenced"] = new("users", ActivityAudience.Administrator, "Silenced personal alerts."),
        ["attention.restored"] = new("users", ActivityAudience.Administrator, "Restored a personal alert."),
        ["access.initialized"] = new("users", ActivityAudience.Administrator, "Saved the customer access record."),
        ["access.paused"] = new("users", ActivityAudience.Administrator, "Paused customer access for review."),
        ["access.opened"] = new("users", ActivityAudience.Administrator, "Confirmed customer access after review."),
        ["customer_identity.requested"] = new("users", ActivityAudience.Administrator, "Requested customer sign-in."),
        ["customer_identity.changed"] = new("users", ActivityAudience.Administrator, "Changed customer sign-in access."),
        ["customer_identity.returned"] = new("users", ActivityAudience.Administrator, "Restored guest sign-in."),
        ["user.provisioned"] = new("users", ActivityAudience.Customer, "Created a user account."),
        ["user.updated"] = new("users", ActivityAudience.Customer, "Updated a user profile."),
        ["user.role.changed"] = new("users", ActivityAudience.Customer, "Changed a user’s role."),
        ["user.login.rejected"] = new("users", ActivityAudience.Partner, "Sign-in was refused."),

        ["customer.autopilot_partner_center_sync.updated"] = new("devices", ActivityAudience.Partner, "Changed automatic device sync settings.", "devices"),
        ["autopilot.partner_center_sync.completed"] = new("devices", ActivityAudience.Customer, "Synced the device inventory.", "devices"),
        ["autopilot.partner_center_sync.failed"] = new("devices", ActivityAudience.Customer, "Could not sync the device inventory.", "devices"),
        ["autopilot.batch.created"] = new("devices", ActivityAudience.Customer, "Created a device upload.", "devices"),
        ["autopilot.batch.validated"] = new("devices", ActivityAudience.Customer, "Validated a device upload.", "devices"),
        ["autopilot.batch.validation_failed"] = new("devices", ActivityAudience.Customer, "A device upload failed validation.", "devices"),
        // A successful submission can still be awaiting registration in Partner Center.
        ["autopilot.partner_center.devices.uploaded"] = new("devices", ActivityAudience.Customer, "Requested device registration.", "devices"),
        ["autopilot.partner_center.device_group.created"] = new("devices", ActivityAudience.Customer, "Requested a new Device Group.", "devices"),
        ["autopilot.partner_center.devices.removed"] = new("devices", ActivityAudience.Customer, "Requested device removal.", "devices"),
        ["autopilot.partner_center.devices.moved"] = new("devices", ActivityAudience.Customer, "Requested a device move.", "devices"),
        ["autopilot.partner_center.devices.move_rollback"] = new("devices", ActivityAudience.Customer, "Tried to undo a device move.", "devices"),
        ["autopilot.upload.result"] = new("devices", ActivityAudience.Customer, "Finished a device upload.", "devices"),
        ["autopilot.move.requested"] = new("devices", ActivityAudience.Customer, "Requested a device move.", "devices"),
        ["autopilot.move.device_result"] = new("devices", ActivityAudience.Customer, "Finished moving a device.", "devices"),
        ["autopilot.move.restore_requested"] = new("devices", ActivityAudience.Customer, "Started restoring a device to its original group.", "devices"),
        ["autopilot.move.restore_result"] = new("devices", ActivityAudience.Customer, "Finished restoring a device to its original group.", "devices"),
        ["autopilot.partner_center.device_group.renamed"] = new("devices", ActivityAudience.Customer, "Requested a Device Group name change.", "devices"),
        ["autopilot.partner_center.device_group.rename_rollback"] = new("devices", ActivityAudience.Customer, "Tried to restore a Device Group name.", "devices"),

        ["licenses.commerce_mode.updated"] = new("licenses", ActivityAudience.Partner, "Changed license request or sync settings.", "subscriptions"),
        ["licenses.commerce_action.created"] = new("licenses", ActivityAudience.Customer, "Recorded a request.", "orders"),
        ["licenses.commerce_action.approved"] = new("licenses", ActivityAudience.Customer, "Approved a request.", "orders"),
        ["licenses.commerce_action.rejected"] = new("licenses", ActivityAudience.Customer, "Rejected a request.", "orders"),
        ["licenses.commerce_action.withdrawn"] = new("licenses", ActivityAudience.Customer, "Withdrew a request.", "orders"),
        ["licenses.commerce_action.completed"] = new("licenses", ActivityAudience.Customer, "Marked a request as completed.", "orders"),
        ["licenses.commerce_action.deleted"] = new("licenses", ActivityAudience.Customer, "Deleted a request.", "orders"),
        ["licenses.sync.skipped"] = new("licenses", ActivityAudience.Customer, "Skipped a subscription sync.", "subscriptions"),
        ["licenses.sync.failed"] = new("licenses", ActivityAudience.Customer, "Could not sync subscriptions.", "subscriptions"),
        ["licenses.sync.completed"] = new("licenses", ActivityAudience.Customer, "Synced subscriptions.", "subscriptions"),
        ["licenses.exported"] = new("licenses", ActivityAudience.Partner, "Exported subscriptions."),

        // Costs, markups and price lists are internal to the partner.
        ["billing.estimate.generated"] = new("billing", ActivityAudience.Partner, "Created an estimate PDF.", "billing"),
        ["billing.markup.changed"] = new("billing", ActivityAudience.Partner, "Changed the default markup.", "markup"),
        ["billing.customer.changed"] = new("billing", ActivityAudience.Partner, "Changed the customer’s billing settings.", "markup"),
        ["billing.region.changed"] = new("billing", ActivityAudience.Administrator, "Changed the region settings.", "region"),
        ["billing.azure_sync.enabled"] = new("billing", ActivityAudience.Partner, "Enabled Azure costs sync.", "billing"),
        ["billing.azure_sync.disabled"] = new("billing", ActivityAudience.Partner, "Disabled Azure costs sync.", "billing"),
        ["billing.azure_sync.requested"] = new("billing", ActivityAudience.Partner, "Requested an Azure costs sync.", "billing"),
        ["billing.azure_sync.failed"] = new("billing", ActivityAudience.Partner, "Azure costs sync failed.", "billing"),
        ["billing.azure_sync.recovered"] = new("billing", ActivityAudience.Partner, "Azure costs sync recovered.", "billing"),
        ["billing.price_list.received"] = new("billing", ActivityAudience.Partner, "Received a price list.", "priceLists"),
        ["billing.price_list.checked"] = new("billing", ActivityAudience.Partner, "Checked a price list that is already active.", "priceLists"),
        ["billing.price_list.published"] = new("billing", ActivityAudience.Partner, "Activated a price list.", "priceLists"),
        ["billing.price_list.review"] = new("billing", ActivityAudience.Partner, "Held a price list for review.", "priceLists"),
        ["billing.price_list.confirmed"] = new("billing", ActivityAudience.Partner, "Confirmed a price list replacement.", "priceLists"),
        ["billing.price_list.restored"] = new("billing", ActivityAudience.Partner, "Restored a previous price list.", "priceLists"),
        ["billing.price_list.failed"] = new("billing", ActivityAudience.Partner, "Could not import a price list.", "priceLists"),

        ["client_secret.prepare"] = new("settings", ActivityAudience.Administrator, "Prepared a credential change.", "settings"),
        ["client_secret.success"] = new("settings", ActivityAudience.Administrator, "Applied a credential change.", "settings"),
        ["client_secret.failure"] = new("settings", ActivityAudience.Administrator, "Could not save a credential change.", "settings"),
        ["client_secret.interrupted"] = new("settings", ActivityAudience.Administrator, "A credential change was interrupted.", "settings"),
        ["client_secret.validation_failed"] = new("settings", ActivityAudience.Administrator, "Could not validate a replacement credential.", "settings"),
        ["client_secret.recovery_from_unreadable_store"] = new("settings", ActivityAudience.Administrator, "Started recovery after the credential store could not be read.", "settings"),
        ["webhook.cleanup"] = new("settings", ActivityAudience.Administrator, "Removed old webhook delivery records.", "notifications"),
        ["webhook.changed"] = new("settings", ActivityAudience.Administrator, "Changed a webhook receiver.", "notifications"),
        ["webhook.test"] = new("settings", ActivityAudience.Administrator, "Tested a webhook receiver.", "notifications"),
        ["webhook.failed"] = new("settings", ActivityAudience.Administrator, "Stopped sending an event to a webhook receiver.", "notifications"),
        ["notifications.changed"] = new("settings", ActivityAudience.Administrator, "Changed request notifications.", "notifications"),
        ["notifications.test"] = new("settings", ActivityAudience.Administrator, "Queued a notification test.", "notifications"),
        ["notifications.claimed"] = new("settings", ActivityAudience.Administrator, "Started sending a notification.", "notifications"),
        ["notifications.waiting"] = new("settings", ActivityAudience.Administrator, "Scheduled another notification attempt.", "notifications"),
        ["notifications.sent"] = new("settings", ActivityAudience.Administrator, "The mail server accepted a notification.", "notifications"),
        ["notifications.failed"] = new("settings", ActivityAudience.Administrator, "Could not confirm notification delivery.", "notifications"),
        ["platform.update.requested"] = new("settings", ActivityAudience.Administrator, "Requested a platform update step.", "updates"),
        ["platform.update.outcome"] = new("settings", ActivityAudience.Administrator, "Finished a platform update step.", "updates"),
        ["backup.requested"] = new("settings", ActivityAudience.Administrator, "Requested a backup or a change to the backup schedule.", "backups"),
        ["backup.outcome"] = new("settings", ActivityAudience.Administrator, "Recorded the result of a backup request.", "backups"),
        ["backup.scheduled"] = new("settings", ActivityAudience.Administrator, "Recorded the result of a scheduled backup.", "backups"),
        ["settings.requested"] = new("settings", ActivityAudience.Administrator, "Requested a change to general settings.", "general"),
        ["settings.outcome"] = new("settings", ActivityAudience.Administrator, "Finished a change to general settings.", "general"),
        ["certificate.credential.created"] = new("settings", ActivityAudience.Administrator, "Created an API credential.", "api"),
        ["certificate.credential.revoked"] = new("settings", ActivityAudience.Administrator, "Revoked an API credential.", "api"),
        ["certificate.credential.deleted"] = new("settings", ActivityAudience.Administrator, "Deleted an API credential.", "api"),
        ["certificate.requested"] = new("settings", ActivityAudience.Administrator, "Requested a console certificate change.", "certificate"),
        ["certificate.refused"] = new("settings", ActivityAudience.Administrator, "Refused a console certificate change.", "certificate"),
        ["certificate.outcome"] = new("settings", ActivityAudience.Administrator, "Finished a console certificate change.", "certificate"),
    };
}
