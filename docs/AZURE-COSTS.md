# Azure costs

**Billing > Azure** shows a customer's provisional monthly Azure estimate before tax.
Choose a month and optionally a subscription to compare days and services. The daily chart has a table
with the same amounts. **Download CSV** exports the selected report with its snapshot date.
Partner administrators see Microsoft cost, markup and customer price. Customer users see
only their own prices.

STYRIMP requests usage automatically from Microsoft Graph Partner Billing. This optional
connection starts off. It is for direct bill partners and indirect providers with usage
billing in the Microsoft public cloud. Live Microsoft behaviour has not been verified.

## Entra administrator

The permission gives the existing **STYRIMP - Partner Center** app read-only access to
billing data across the **whole partner account**, including customers outside this console.
STYRIMP - MSP needs no change. No customer tenant permission is required.

1. Sign in to the [Microsoft Entra admin center](https://entra.microsoft.com/) in the partner
   tenant. Open **Entra ID > App registrations > All applications** and choose the existing
   STYRIMP - Partner Center app ([setup guide](APP-PARTNER-CENTER.md)).
2. On **Overview**, compare **Application (client) ID** with the installation's
   `PARTNER_CENTER_CLIENT_ID`. Stop if they differ.
3. Under **Manage > API permissions**, select **Add a permission**. Under **Microsoft APIs**,
   select **Microsoft Graph > Application permissions**. Find and select
   `PartnerBilling.Read.All`, then choose **Add permissions**.
4. Have a **Privileged Role Administrator** or **Global Administrator** review all requested
   permissions. Select **Grant admin consent for <tenant>**, confirm with **Yes**, then
   **Refresh**. Application Administrator and Cloud Application Administrator alone cannot
   grant Microsoft Graph application roles.
5. Check the Microsoft Graph row for `PartnerBilling.Read.All`. **Type** should be
   **Application** and **Status** should show **Granted for <tenant>**. A successful token
   request alone cannot establish billing access. Verify it with the first successful
   **Sync now** and check for the expected usage.

Microsoft Learn documents the [application permission controls and status](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-daemon-app-python-acquire-token#grant-api-permissions-to-the-daemon-app),
[tenant-wide consent roles and steps](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/grant-admin-consent)
and [unbilled usage export permission](https://learn.microsoft.com/en-us/graph/api/partners-billing-unbilledusage-export?view=graph-rest-1.0).
Use only the permission named above for this feature.

## Partner administrator

1. Check the partner currency in **Settings > Region** and enable background jobs in
   **Settings > General**. Allow the [outgoing connections](INSTALL.md) from the API.
2. Open **Billing > Azure sync**, turn on **Sync Azure costs daily** and choose
   **Sync now**. If the scheduled worker has already started, let it finish.
3. Check **Last successful sync** and the dates and unknown customer counts in **Monthly
   snapshots**. Choose a customer, then open **Billing > Azure**.

The worker checks for due work every five minutes. After both periods answer, the next
daily check is at 03:00 UTC. Microsoft prepares the current and preceding months separately.
One can update while the other fails. The page names the period, the step and the reason. Turning sync off stops new requests and keeps the
stored estimates. It leaves Entra consent in place.

| Status or symptom | What to do |
| --- | --- |
| Off | Complete consent, then enable sync when ready. |
| Waiting for first sync or queued | Allow a worker cycle. Check background jobs if it stays queued. |
| Syncing | Wait for Microsoft to prepare the export. An interrupted operation resumes automatically. |
| Up to date | Check the snapshot date and data cutoff for the selected month. |
| Sync failed, missing permission | Recheck the app ID, Application permission and tenant consent above. Retry after consent takes effect. |
| Refused sign-in | Verify the partner tenant, integration client ID and current secret. Correct expired credentials and retry. |
| Not eligible or request not accepted | Check the partner billing currency. Confirm partner type, usage billing and public cloud with the CSP administrator. Consent alone cannot make an account eligible. |
| No data | Check the partner currency and whether usage exists. A period with no available data can be a successful response. Check again after the next update. |
| Throttled or temporarily unavailable | Wait for the next attempt. The worker backs off and respects Microsoft's retry interval. |
| File list | Microsoft finished the export, but its description could not be used: wrong tenant, unknown file format, wrong file count or no Microsoft storage address. Check the partner tenant in Settings. Report the shown reason if it recurs. |
| Download or File check | A usage file arrived incomplete or damaged. An interrupted transfer continues with the same export at the next attempt. Expired access or a damaged file leads to a new export. Allow the storage addresses in [outgoing connections](INSTALL.md). |
| Usage lines | One line has a missing or unusable value. The whole period is refused so that no amount is lost silently. Report the shown field name. |
| Saving | Check the free disk space and the database. |
| Kept earlier data | The replacement was empty, ended earlier or contained fewer lines for the preceding month. Review the date before using the estimate. |
| Out of date | Check for a failed or disabled sync. A report warns after 48 hours without a complete successful sync or when the earlier snapshot was kept. |

## When a sync fails

Each failed period on **Billing > Azure sync** shows four things: the kind of failure, what STYRIMP
knows about the cause, **one next step** with a link, and whether and when STYRIMP tries again.
The kind comes from the step that stopped. STYRIMP names a cause only where it saw it.

| Kind | Meaning | Next step | Retries by itself |
| --- | --- | --- | --- |
| Access to Microsoft is missing or was refused | The app could not sign in, or Microsoft refused the request or the file list. STYRIMP cannot see whether the permission or the consent is missing. | [Entra administrator](#entra-administrator) for a refusal. **Settings > App registrations** for a failed sign-in. **Settings > Region** and your CSP administrator when Microsoft did not accept the request. | Once a day at 03:00 UTC, or at once with **Sync now** after the fix. |
| Microsoft is temporarily unavailable or limiting requests | Microsoft billing or its storage did not answer, the export expired or Microsoft could not prepare it. | None. | Yes, with pauses from 5 minutes up to 4 hours. Microsoft's own waiting time is respected. |
| STYRIMP could not verify the export | The format, the file count, a file or a usage line did not match what STYRIMP accepts, or the currency differs. The whole period is refused. | Currency: **Settings > Region**. Other tenant: the partner tenant in the app settings. Everything else: send the support line. | Yes, with the same pauses. A changed Microsoft format will not fix itself. |
| STYRIMP could not save the usage | Disk or database problem on this installation. | Check free disk space and the database, then **Sync now**. | Yes. |
| The cause is not known | An unexpected error. | Send the support line. | Yes. |

A failed run never changes a snapshot. The last good figures stay in **Monthly snapshots**
with their date. Rows of an affected month say **From the last successful sync**.
**Next attempt** shows the time of the next try.

**The sync worked, but Microsoft reported no usage.** The page then says that the last sync
succeeded, when, and that Microsoft reported no usage. This is not proof that there is none:
STYRIMP cannot tell from an empty answer whether there was no usage or Microsoft returned
nothing for another reason. STYRIMP draws no conclusion about permissions from an empty
answer. A refusal by Microsoft appears as a failure. Compare with Azure usage in Partner Center.

**Support line.** Each failure shows one line to copy, for example
`STYRIMP 0.4.18; azure-sync; period=last; stage=manifest; code=invalid:manifest-format; attempt=2026-12-26T03:08Z; failures=3`.
It holds only the product version, the period, the stage, the fixed code, the time of the
newest attempt in UTC (the time of the failure itself is not stored per period) and the number of failures of this
period in a row. It never holds anything that Microsoft sent, an address, a tenant, customer or
operation ID, a token or an amount.

## Reading the numbers

Every snapshot is **Provisional**, including past months. Microsoft can report usage late
or stop returning a period while preparing invoices. **Data through** is the latest usage
date in the export. **Updated** is when STYRIMP last replaced that month's snapshot.
A past month keeps its last snapshot when it disappears from the source.

The charge start determines the month. Negative credits and corrections reduce the total.
Reservations and savings plan purchases are excluded. Compare the same number of days in
the previous month when available in the same currency. This estimate is separate from invoices.
Set **Azure markup** in **Settings > Markup and customers** or on the customer page.
The customer Azure rate takes precedence, followed by the partner Azure rate, the
customer license rate and the partner license rate. Zero means no markup. Clearing
a field restores inheritance. Both `customers` and `billing_settings` store the optional
Azure rate in `azure_markup_percent` (nullable numeric(6,2)). With no rate, prices are on
request. The [API contract](API.md#azure-usage-estimates) explains rounding.

STYRIMP matches tenant IDs on every sync and stores aggregated amounts only for known
customers. Newly added customers appear after the next sync that includes their usage.
Older periods that Microsoft no longer returns cannot be reconstructed.

## Customer users

A partner administrator turns on **Azure billing** under the customer’s **Portal access**.
It starts off for existing customers, even when **Azure** and **License billing** are on.
A customer administrator can turn it off again under **Portal modules**. Billing readers
and customer administrators open **Billing > Azure** without needing subscription access.
With only one billing area enabled, Billing opens its report directly.
Ask your administrator about missing access and your partner about missing prices or
outdated estimates. The CSV has the same scope as the report.
