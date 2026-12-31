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
The [Microsoft invoice import](PARTNER-INVOICES.md) uses the same grant. If it is
already in place, go to step 5. Neither sign-in app needs a change.

1. Sign in to the [Microsoft Entra admin center](https://entra.microsoft.com/) in the partner
   tenant. Open **Entra ID > App registrations > All applications** and choose the existing
   STYRIMP - Partner Center app ([setup guide](APP-PARTNER-CENTER.md)).
2. On **Overview**, compare **Application (client) ID** with the active client ID under
   **Settings > App registrations**. Stop if they differ.
3. Under **Manage > API permissions**, select **Add a permission**. Under **Microsoft APIs**,
   select **Microsoft Graph > Application permissions**. Find and select
   `PartnerBilling.Read.All`, then choose **Add permissions**.
4. Have a **Privileged Role Administrator** or **Global Administrator** review the
   request and [existing grants](APP-REGISTRATION.md#clean-up-an-existing-app).
   **Grant admin consent** applies the whole list and [removes unlisted tenant-wide grants](https://learn.microsoft.com/entra/identity/enterprise-apps/restore-permissions).
   First list every tenant-wide permission you need to keep. If any cannot be listed,
   stop and [grant only the billing role through Microsoft Graph](https://learn.microsoft.com/graph/api/serviceprincipal-post-approleassignedto?view=graph-rest-1.0).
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
2. Open **Billing > Azure sync** and turn on **Sync Azure costs daily**. This queues the
   first sync if background jobs are active. If you turn sync off and on again, the worker
   waits at least one minute from its last attempt. Use **Sync now** for a later refresh.
3. Check the current and previous month separately. When estimates are available, choose
   **Open Azure report** or select a customer and open **Billing > Azure**. A partner report
   opened during a sync refreshes when a new snapshot arrives. Check the dates and unknown
   customer counts in **Monthly snapshots**.

The worker checks for due work every minute. After both periods answer, the next daily
check is at 03:00 UTC. Microsoft prepares the two exports separately. A month can become
available while the other is still pending or has failed. **Last successful sync** is the
time both periods had answered. Until then, the first available snapshot has its own date.

**Earliest next check** is the earliest known time STYRIMP can look again. A worker can
start later. The page refreshes every 15 seconds while visible. A pending Microsoft invoice
can hold up usage because STYRIMP reads one type of export at a time. Turning sync off stops new requests
and keeps stored estimates and Entra consent in place.

| Status or symptom | What to do |
| --- | --- |
| Off | Complete consent, then enable sync when ready. |
| Waiting for first sync or queued | Allow a worker cycle. Check background jobs if it stays queued. |
| Syncing | Check which month is pending and when its export was requested. Preparation is the last saved step until the download and import finish. An interrupted operation resumes automatically. |
| Up to date | Check the snapshot date and data cutoff for the selected month. |
| Sync failed | See [When a sync fails](#when-a-sync-fails). |
| Kept earlier data | The replacement was empty, ended earlier or contained fewer lines for the preceding month. Review the date before using the estimate. |
| Out of date | Check for a failed or disabled sync. A report warns after 48 hours without a complete successful sync or when the earlier snapshot was kept. |

## When a sync fails

Each failed period on **Billing > Azure sync** shows the kind of failure, what STYRIMP observed,
**one next step** with a link, and the time of the next attempt. STYRIMP names only what it saw.
When both periods fail with the same code, the page explains it once and keeps one support line
for each period.

| Kind | What STYRIMP observed | Next step |
| --- | --- | --- |
| Access to Microsoft is missing or was refused | The app could not sign in, or Microsoft answered 401 or 403 to the request or to the file list. | Refusal: check the permission `PartnerBilling.Read.All` and its consent under [Entra administrator](#entra-administrator). These are the usual causes. STYRIMP does not see the reason Microsoft gave. Sign-in: check the secret, its expiry and the IDs under **Settings > App registrations**. |
| Microsoft is unavailable, limiting requests or did not keep the export | No answer, an error, a request to slow down, a 404 or 410 for the export, a 403 or 410 from storage, or an interrupted transfer. | None. STYRIMP asks again, with a new export where needed. If it stays for more than a day, send the support line. |
| STYRIMP could not verify the export | The format, the file count, a file or a usage line did not match what STYRIMP accepts, the export names another partner tenant than the configured one, or the currency differs. The whole period is refused. | Currency: **Settings > Region**. Another tenant: compare the partner tenant ID of STYRIMP - Partner Center in **Settings > App registrations**. Everything else: send the support line. |
| STYRIMP could not save the usage | Disk or database problem on this installation. | Check free disk space and the database. |
| The cause is not known | Microsoft did not accept the request (HTTP 400), or an unexpected error. | For a rejected request: check the partner billing currency in **Settings > Region** and ask your CSP administrator whether the partner account is eligible for Azure usage billing in the public cloud. Otherwise send the support line. |

STYRIMP tries again by itself while background jobs are on, and the page shows the time. That time is when the job continues the
period: the pause after the failure, but not later than the daily run at 03:00 UTC, and never before
a waiting time that Microsoft set. After you fixed the cause, **Sync now** asks again earlier, but it
also waits for a waiting time that Microsoft set.

A failed period leaves its snapshot unchanged. **Monthly snapshots** keep the last stored figures,
and each row shows when it was updated.

**While a sync is queued or running,** the last stored failures stay visible, each with its own time
and version, until the new result replaces them. The page explains when a pending Microsoft invoice has to finish first.

**Download limits.** Each file of an export may take three minutes, counted from the request, and
all its files together 15 minutes. Past either limit nothing of that month is stored and STYRIMP
tries again. A file over its own limit counts as an interrupted download. When all files together
take too long, the page says that the connection was too slow for this export
(`download-too-slow`): check how fast this server downloads from Microsoft storage and whether a
proxy or firewall slows HTTPS down, then choose **Sync now**. Microsoft invoices have the same limits.

A run starts the second period only within its first two minutes. Otherwise that period follows at
the next check, unless Microsoft asked to wait.

**Timing information.** The API logs one timing summary per usage run. It gives elapsed
milliseconds for requests, polling waits inside the worker, downloads, publication and
the whole run, plus file counts and compressed bytes for completed downloads. Publication
includes file checks, parsing and storage. Time between worker runs is outside these figures.
The timing entry contains no identifiers, addresses, amounts or provider responses.

**Where the files come from.** Microsoft names the download address in its answer to STYRIMP's own
export. STYRIMP takes it only from there and accepts two kinds: a Microsoft storage account
(`*.blob.core.windows.net`, `*.dfs.core.windows.net` and the `storage.azure.net` zones) and an Azure
Front Door endpoint (`*.azurefd.net`). Anyone can create names of both kinds, so the name proves
nothing. What counts is that Microsoft Graph names the address over STYRIMP's signed-in connection.
The download sends no sign-in token, follows no redirect and needs the access key from the same answer. For any
other address the fixed code names its kind, for example `manifest-storage-national`, and nothing is
downloaded. The address itself is not kept. Microsoft invoices use the same check, and the failure
event records the same code.

**The sync worked, but Microsoft reported no usage.** The page then says that the last successful
sync on a date returned no usage, also when a later attempt failed. This is not proof that there
is none. STYRIMP cannot tell from an empty answer whether there was no usage or Microsoft returned
nothing for another reason, and draws no conclusion about permissions from it. A refusal by
Microsoft appears as a failure. Compare with Azure usage in Partner Center.

**Support line.** Each failure shows one line to copy, for example
`STYRIMP 0.4.20; azure-sync; period=last; stage=manifest; code=invalid:manifest-format; attempt=2026-12-26T03:08Z; failures=3`.
It holds only the version it failed with (in the form `1.2.3`, optionally with a short suffix such as
`-rc1`, otherwise `unknown`), the period, the stage, the fixed code, the time of this failure
in UTC and the number of failures of this period in a row. A failure stored by
0.4.19 or older has no time and version.
It never holds anything that Microsoft sent, an address, a tenant, customer or operation ID, a
token or an amount.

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

## Month-end forecast

For the current billing month, compare **so far** with the **month-end** forecast.
**Subscriptions** shows each forecast beside that subscription's figures. Select a
subscription to see its calculation in the summary. Customers see their own price
only. A partner administrator can still see the Microsoft forecast when a customer
price is unavailable. The CSV continues to show recorded usage only.

The first forecast is available after the update on the 10th of the month (UTC).
The page shows update times in Vienna time. An update on 10 March UTC uses usage
through 7 March for the daily average. It leaves out the update day and the two
preceding days because usage can arrive late.

For each subscription, STYRIMP starts with **everything reported so far**, including
recent purchases and credits. It adds only the expected recurring charges still
to come. The forecast never falls below the amount already shown.

- The average starts on the first recorded usage day of the month. Later days
  without recorded usage count as zero through the cutoff. The report tells you how
  many such days there are, counted separately for each subscription.
- With fewer than seven calendar days from first usage this month through the cutoff, the
  subscription contributes only its amount so far. Other subscriptions still get
  their forecasts.
- A service with positive charges on at least two days in the sample counts as
  recurring. A service charged on only one sample day counts as a one-off.
  Credits also count once. The stored service totals have no purchase type.
  A second purchase under the same service can look like recurring usage, and a
  service charged only once so far could recur.
- For each recurring service, STYRIMP multiplies the daily average by the days
  after the cutoff. It subtracts that service's charges already reported for these
  days and adds the difference only if positive. A sudden high charge in one
  service does not reduce the forecast of the others. For example, €2 per day for the first
  nine days of March and a separate €5 credit give €13 so far. Using 1 to 7 March,
  STYRIMP expects €48 for the remaining 24 days. It already has €4 for 8 and
  9 March, so the forecast is €13 + €44 = €57 before markup.

The forecast assumes steady usage. New services, stopped subscriptions and late
reports can make it less reliable. A failed previous-month export alone does not
block a fresh current-month forecast. There is no forecast while sync is off, after
a failed current-month export, when an earlier snapshot was kept or when the
current snapshot is over 48 hours old. Customers see a general notice about
outdated usage when the sync is off or has failed.

## Customer users

A partner administrator turns on **Azure billing** under the customer’s **Portal access**.
It starts off for existing customers, even when **Azure** and **License billing** are on.
A customer administrator can turn it off again under **Portal modules**. Billing readers
and customer administrators open **Billing > Azure** without needing subscription access.
With only one billing area enabled, Billing opens its report directly.
Ask your administrator about missing access and your partner about missing prices or
outdated estimates. The CSV has the same scope as the report.
