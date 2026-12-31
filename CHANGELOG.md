# Changelog

Versions follow `MAJOR.MINOR.PATCH`. The newest is first. Dates are DD.MM.YYYY.

## 0.4.21 · 31.12.2026

### New

- **New app registrations.** Copy ready-made Entra manifest blocks from setup or `--prepare` for staff and customer sign-in.
- **Replace the staff sign-in app.** In Settings > App registrations, check the new MSP app and run a trial sign-in. Switching signs staff out. Customers stay signed in. If no partner administrator signs in within 30 minutes, STYRIMP restores the previous app automatically. See [staff app replacement](docs/APP-MSP.md#replace-the-staff-app) and [SSH recovery](docs/INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable).
- **License requests in Orders.** Partner administrators can reopen an unconfirmed completion within 30 days with a note, or choose **Could not complete** on an approved request and explain why to the customer. Orders keeps the previous completion and check. Only one request can be open per license subscription.
- **One setup list to the first customer.** **Finish setup** on Overview now runs from Partner Center to the first backup: find and add the customer, choose what the customer may use, read devices and licenses, turn on customer sign-in, approve the first person and back up. Each step shows **Done**, **Waiting for** somebody (STYRIMP, Partner Center or a person at the customer), a next action, or **Could not check** with where to look. A step is done only when STYRIMP read the evidence. Every link opens the exact page, which offers **Back to Overview**. Installations that finished setup do not see it again, and **Hide next steps** works as before. The update changes no stored data.
- **The first customer is read by itself.** After the first customer is added, STYRIMP queues the existing read-only device and license syncs for the areas that are on. It is tried once. If queueing fails, setup says so at once and the regular hourly sync reads the customer anyway, or you choose Sync now. Two administrators adding customers together decide once. If background jobs are off, no sync is on or Partner Center asks to wait, the customer page and the list say so and name the next step. Only the first customer's own result counts. It reads only.
- **Back up now in Finish setup.** One button runs a backup with your saved backup settings, waits for the host and closes the step only when the host lists a verified backup. It never starts by itself and never changes the schedule.
- **End service.** Partner administrators can [review open work and access](docs/GETTING-STARTED.md#end-service-for-a-customer), export requests and licenses, and record or undo manual Microsoft checks before suspending a customer. Suspension keeps records and leaves subscriptions and consent unchanged.
- **Connection status.** **Settings > Connection status** shows in one list whether syncs, invoices, accounting, FLYTIMP, mail, webhooks, backups, the certificate and app secrets work, with the last success, the affected customers and the next step.
- **Recurring sales.** **Billing > Recurring sales** shows partner administrators the selling price, partner cost and margin of all active license subscriptions at current list prices, separate by currency and billing cycle. Missing prices and outdated inventories are marked.
- **Estimated request costs.** The license cart estimates added seats and says when a price is missing. In **Orders**, partner administrators see today's selling price and partner cost in the request details. STYRIMP saves no price with the request.
- **Azure month-end forecast.** Azure costs show what the current month is likely to reach, for each subscription and in total. The forecast is available from the update on the 10th of the month (UTC). It projects services charged on at least two sample days, counts credits and single-day charges once and says what it leaves out. Customers see their own price only. See [how it is calculated](docs/AZURE-COSTS.md#month-end-forecast).
- **Alerts by customer.** Overview and the bell group alerts by customer and show when the license inventory was last confirmed. Return deadlines, term ends and suspensions stay visible after a failed sync. Silencing the sync warning leaves other alerts unchanged. A few warnings silenced before the update can appear once more.
- **License reminders by email.** Partner administrators can turn on staff summaries of upcoming term ends and return windows, start them 8 to 60 days ahead, and dismiss a single deadline or restore it within 30 days. Both switches start off, and customers receive no summary. See [license reminders](docs/GETTING-STARTED.md#license-reminders).
- **End of term is read automatically.** STYRIMP reads every hour what happens at the end of terms that are due within 60 days, for customers with automatic license sync on. The subscription list, renewal planner, details and alerts agree on the newest check. A value turns **Unknown** when the last read failed, after 48 hours or once the term is over, also on a page that stays open.
- **Assigned seats on a seat reduction.** Partner administrators can enter how many seats are assigned, with the time they read it. STYRIMP warns if the requested total is lower and marks a reading older than seven days. Customers do not see it.
- **Guided change requests.** Each request shows how the change could affect the person, warns when it concerns the author or the last approved customer administrator, and lists the manual steps with values to copy, what to check and how to undo it. STYRIMP still changes nothing in Microsoft 365.
- **Customer service report.** On a customer's page, partner administrators can preview a monthly report with licenses, seat changes, requests, device work and billed Azure usage, then print it or save it as a PDF. It marks outdated, unfinished and unconfirmed figures and never contains partner costs. STYRIMP does not send it.

### Changed

- **Azure usage and Microsoft invoices.** Both workers check every minute. Turning on Azure sync queues the first run immediately. Follow each month in **Billing > Azure sync** and open estimates as soon as they are available.
- **Microsoft invoices.** Failed imports now show what stopped the import, what to do next and a support line you can copy without sharing invoice data. When you import a failed invoice again and its amount is verified, the comparison is available at once.
- **Invoices that do not add up.** A Microsoft invoice whose lines differ from the listed amount is now stored and shown as **Not verified**, with the exact difference. It is left out of verified totals. Lines that were verified once stay until a newer export adds up, and a number stored in two spellings is counted once. After going back to an earlier version, do not use **Import one invoice** for such an invoice. See [when the lines do not add up](docs/PARTNER-INVOICES.md#when-the-lines-do-not-add-up).
- **Settings forms.** General, Notifications, Accounting and customer numbers ask before typed input is discarded and stay open while a save is running. Notifications keeps what another administrator changed while you were editing, and does not send a mail password to a server that changed meanwhile. If the host restores the previous general settings, your edits stay in the form.
- **Registering devices.** STYRIMP asks before it discards devices you typed or chose and have not sent.
- **Slow downloads.** Azure usage and Microsoft invoice downloads end after 15 minutes per export, store nothing partial and say when the connection was too slow. A slow month no longer holds back the other one.
- **First installation.** Setup asks for the console name, certificate and two required apps. It checks each secret immediately and lets you correct one value or pause while consent takes effect. Use `--advanced` for optional settings. Status shows machine readiness, administrator sign-in and the last saved Partner Center result separately. Switching or returning to an MSP app requires a fresh administrator sign-in.
- **Reinstalling with retained data.** If the original MSP or Partner Center registration was retired, setup continues when it can verify an active replacement for that app.
- **Guest sign-in has ended.** Customers who relied on guests lose access until they sign in through their organisation and a partner administrator approves a role. Review **Settings > Customer sign-in > Former guest accounts**. [Move each person](docs/GUEST-ISOLATION.md) and verify access. Existing approvals, roles, change request permissions, links and history stay in place.
- **Staff must be partner directory members.** On 0.4.18 or earlier, install [0.4.20](https://github.com/Rismondo-NET/STYRIMP/releases/tag/v0.4.20) first. If you already have 0.4.19, you can update directly. Add the `acct` claim to access tokens in STYRIMP - MSP, then sign in again as a member with `Partner.Admin`. Update within seven days. The early check stops the update without interrupting service if proof is missing. A failed check during migration interrupts service while the previous version is restored. If you see a generic migration failure, check staff confirmation before retrying.
- **Before updating**, check that MSP and Partner Center use the same partner directory. If you changed the MSP app, [reload the installed services](docs/APP-MSP.md#change-the-msp-app-on-the-installed-version) before signing in again. Existing sessions must prove membership. Removing an old customer link requires a new staff sign-in.
- **Restore and rollback.** Use the installed restore script. A restored database can still restart after a failed update with the same MSP app and tenant. It still needs a staff check for the next update if the backup predates the switch.
- **Release archives now end in `.tgz`.** See [update and rollback instructions](docs/INSTALL.md#before-updating-to-0421-or-later). Rolling back to 0.4.19 or 0.4.20 reopens guest sign-in.
- **Check manifest sorts its findings.** The result says what blocks sign-in, shows the `acct` staff check on its own for the MSP app and lists everything that works today as recommendations. Missing OpenID Connect list entries, extra redirects and implicit grant are recommendations. Review unused Partner Center settings with the owner using the [app cleanup guide](docs/APP-REGISTRATION.md#clean-up-an-existing-app).
- **Autopilot devices.** Search and filter the first devices while the rest load. Sorting, selection and CSV export wait for the full list. If the list expires, STYRIMP starts again once. If loading fails, you can still see the devices already loaded and refresh the list. External API clients that read the pages more than two minutes apart now receive `409 DEVICE_LIST_EXPIRED` and start again without a `cursor`.
- **Long lists.** Activity, Microsoft invoices and the license catalogue show the rows near you as you scroll. Add customer shows how many customers have loaded and fetches more as you scroll. In Unusual costs, you can show more changes and invoice lines beyond the first 25.
- **Keyboard navigation.** Keep your place when removing filters, clearing a selection, retrying a page or waiting for devices to finish loading. Jump straight to the Request cart at any screen size. Screen readers name the item each row action affects, with the right row number. Long addresses and product codes wrap between their parts, and Former guest accounts fits on phones.

### Fixed

- **FLYTIMP.** An answer without an app list or an issue list counts as a failed read. STYRIMP keeps the last software report instead of replacing it with an incomplete one.
- **Sync times in the future.** A device or license sync dated more than five minutes ahead of the server clock no longer counts as current and no longer blocks a new sync.
- **Safer device moves.** STYRIMP checks every page before removal, requires an existing destination and leaves at least one device in each source group. It blocks separate removals from the groups involved and can restore the saved profile when a new registration has none. Older moves that already removed a device can try once to create a missing group. If a device is missing, a return fails or a move is unconfirmed, Operations names the original group and explains what to check before registering again.
- **Notifications.** A mail recipient that the mail server refuses is recognised from the server's own answer.
- **Connection status.** A paused reminder no longer counts as waiting mail, and the evidence shown for each connection is corrected.
- **Webhooks and setup.** A request that could not be completed is no longer reported as rejected. Setup refuses host names that are too long for a Microsoft sign-in address.

## 0.4.20 · 30.12.2026

### Known issue

- **Moving Autopilot devices.** Until you install 0.4.21, choose an existing destination group and leave at least one device in the group you move from. If Microsoft refuses the new registration after the old group disappeared, the device can stay unregistered. **Operations** then says so. Register the device again in STYRIMP or Partner Center. Installations with device changes turned off are not affected.

### Fixed

- **Azure sync and Microsoft invoices.** Exports that Microsoft delivers through Azure Front Door are accepted. If a firewall limits outgoing connections, also allow HTTPS to `*.azurefd.net`. Azure sync tries again by itself. Invoices that failed on the day of the update are read the next day. Any other address is still refused. The Azure support line, or the failure event of an invoice import, names its kind without the address.
- **Azure sync status.** Each failure shows its own time and version, also while a new sync runs. The warning is laid out in one column again.

### Before updating

- **From 0.4.19 in the console**, first complete the **Staff check** under **Settings > App registrations**. Without it the update stops and 0.4.19 keeps running. A manual update does not need the check. See [From 0.4.19 to 0.4.20](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.20/docs/INSTALL.md#from-0419-to-0420). Guest sign-in keeps working in this version.

### Changed

- **App registration dialogs.** **Show setup** and **Check manifest** are up to 1040 pixels wide. Setup lists its steps on the left and shows one at a time, with the values lined up beside their labels. The check groups its results into changes, separate checks and hints. Up to 800 pixels wide, or in a low window, both fill the screen and show everything below each other.

## 0.4.19 · 30.12.2026

### New

- **Renewal planner.** Partner administrators can filter Subscriptions by the next 30, 60 or 90 days, compare active seats with last month, check scheduled changes and open requests, and record a renewal request.
- **Approved license changes.** Orders shows staff when Partner Center already shows the requested seat count or status. Staff check the value and time before marking the request completed.
- **Completed license changes.** Orders checks completed requests against Partner Center. Staff can compare the observed value with the request and see differences in Overview. Completion stays manual.
- **End of term.** Partner administrators can open a subscription to check the scheduled action and returnable seats. Both portals now show auto-renew off without assuming the subscription will stop. You can request cancellation at renewal even with auto-renew off. Orders shows when the schedule last matched. After renewal, STYRIMP waits for a sync showing the requested new term or deletion of the original term. It keeps checking disabled and expired subscriptions. A subscription still active the day after a scheduled cancellation appears in Overview until a check matches. Renewal reminders stop when licenses or license sync is off.
- **First installation.** Run `sudo ./deploy/install.sh --prepare` to check the VM and print the exact Web addresses for app registration. Setup then asks only for the address, the certificate and the two apps, and fills in the usual defaults. If it is interrupted, run it again to keep your non-secret answers or start over.
- **Favourite licenses.** Select the star next to a license in the shop to keep it, and choose **Favourites** to show only those. They are saved for you and the customer, so they follow you to every device, and nobody else sees them. The list keeps its order. A license that leaves the price list stays saved and comes back when it returns. Up to 200 per customer. The update adds one table to the database.
- **Billed cost per customer.** **Billing > Microsoft invoices > Billed cost** compares what Microsoft billed you for one customer in two months, per product and SKU: amount, quantity and difference, with a total per currency. It uses only imported, verified invoice lines. A month without a verified invoice says No data instead of zero, currencies are never added, and yearly or three-year charges billed up front are kept apart from monthly charges. Partner administrators only.
- **Replace an app registration.** In Settings > App registrations, partner administrators can check a new Partner Center or Customer Portal app, review who and what will be affected, then switch without restarting. Keep the previous pair for recovery until access is verified. **Replace secret** keeps the current client ID.
- **Recovery over SSH.** Restore the previous app or return to the original registration. A normal Partner Center switch waits until running device operations have finished. Recovery over SSH never waits; it shows how many are running.
- **Customer invoices in Billing.** Read invoices, credit notes and open balances by currency and download the latest listed PDF. The balance can also include payments on account. Microsoft invoices stay separate.
- **Settings > Accounting.** Partner administrators can set up a read-only service, check the connection and link customer numbers. The connection and each customer’s Invoices switch start off.
- **Security checks.** Partner administrators can review app expiry dates, backups, mail encryption, API credentials and customer access under **Settings > Security checks**. Open a row for the evidence and the next step.
- **Customer tags.** Partner administrators label customers, filter the list by tag or by no tag, search tags and export the matching customers as CSV. Customers never see tags. The update adds one column to the database.
- **Non-binding quotations.** Save an estimate, review the draft in Billing and send it to the customer portal. Customers can download the saved PDF and accept or decline. Partner administrators can turn an acceptance into local license requests. No email or order is sent. The update adds one table.
- **Return windows.** Overview names subscriptions whose cancellation window closes within 48 hours, nearest first, with the deadline in Vienna time and the time of the last sync. **Licenses > Subscriptions** has the filter **Return window open** for all open windows. Neither says how many seats can be returned: prepare a change to read that from Microsoft. Data older than 48 hours asks for a sync instead. Partner administrators only. The update changes no stored data.
- **Next steps on Overview.** After setup closes, Overview lists what is still open: upload a price list and set a markup, turn on customer sign-in, review the first request. Each step has its button and appears only when STYRIMP could check it. **Hide next steps** removes the panel in this browser, and it returns when another step opens.

### Changed

- **Activity over the API.** API credentials no longer receive entries that only partner administrators see in the console, for example changed customer tags or guest suspensions. Webhooks already left them out.
- **First sign-in and first approval say what to do next.** The page for a staff account without a role names the Entra steps for the first administrator. A person waiting for approval sees their account and organisation, and is told that STYRIMP sends no email about the decision. Approving a request reminds you to tell the person. An empty request list says when it stays empty because no customer has sign-in on.
- **The setup list uses the names of the pages.** The price step reads **Upload price list**, offers **Set markup**, and says that customers see prices after both. The notice for a shop without markup links to the default markup under Settings and no longer points to Billing.
- **Enter no longer discards your setup answers.** At the last question of the guided setup, Enter asks again, and only `cancel` ends it. Declining Docker returns to the summary. The README leads from the check to the first sign-in.
- **Azure usage and Microsoft invoices from newer storage addresses.** STYRIMP now also accepts the Data Lake and DNS zone addresses that Microsoft documents for its storage. Every other address is still refused. A refusal now tells a wrong host, a malformed address and a missing access key apart, without showing the address: for Azure usage in the support line, for Microsoft invoices in the detail of the audit record in the database.

### Fixed

- **Column headers stay whole.** A header such as Devices no longer breaks inside the word on a narrow screen or with a wide font. Each column is at least as wide as its longest header word, and the resize handle is easier to grab.
- **Change requests after a refused action.** When a change is refused, for example because the customer was suspended in the meantime, the page stays and shows the reason above the list. The page is replaced only when the list itself cannot be read.
- **Old favourites can be removed.** Favourite licenses that had left the price list still counted toward the limit of 200 but were hidden. They are now listed under the filters, and each one can be removed, or all at once.
- **Clearer device import errors.** When a CSV file has a column that is not supported or appears twice, the message names the column.
- **Better names for assistive technology.** The account menu is announced as a group called Account, and the Azure cost tables are named by what they list instead of by a single word such as Date.
- **Links are easier to hit.** Text links in lists and activity are at least 24 pixels tall to point at.
- **The request list keeps its place after you approve.** On a slow computer the list could jump to the top and the focus could land on another row. Scroll position and focus now return once the refreshed rows are shown.
- **Partner Center asking to wait no longer keeps you waiting for hours.** A page you have open now waits at most 10 seconds in all for Partner Center to be ready, however many retries or pages it needs, and gives up after four minutes at the latest. When Partner Center asks for a longer pause, STYRIMP says so at once, for example "Partner Center is busy. Try again in about 2 minutes.", and sends nothing more before that time. This includes sign-in and adding a customer, which showed a general failure before. The buttons to try again stay locked and show the time until it passes. Automatic syncs and device operations behave as before.

### Prepare for the next update

- **Staff check.** In Entra ID > App registrations > STYRIMP - MSP > Token configuration, add the optional claim `acct` to the access token. No new permission is needed. Sign out and sign in again as a partner administrator who is a member of the partner directory. Check the confirmation date in **Settings > App registrations**. The next update will require confirmation within the last seven days and will refuse guest staff accounts. This version leaves access unchanged.

## 0.4.18 · 30.12.2026

### New

- **Guided app setup.** In Settings > App registrations, choose Show setup for installation-specific values, redirect addresses, permissions and consent steps.
- **Check a manifest locally.** Paste Microsoft Graph JSON or choose a file to compare an app with STYRIMP. The browser sends and saves nothing. Consent, assignments and expiry still need a separate check.
- **Customer sign-in on the customer page.** The page of a customer shows whether people sign in with their own account, how many wait for approval, how many are approved, and when a sign-in or request was last seen. Turn it on or off there, copy the consent link and manage the people. **Settings > Customer sign-in** keeps the setup of the app.
- **Guest or own account at a glance.** People, the customer drawer and the account menu show whether somebody uses a guest account in your tenant or the customer's own account.
- **Sign-in problems in Overview.** Waiting requests and customers whose sign-in cannot work because the app is missing appear there and in the bell.
- **Azure sync failures say what to do.** **Billing > Azure sync** tells missing access, a failed sign-in, an unavailable Microsoft and an export STYRIMP could not verify apart, names one next step with a link, shows when STYRIMP tries again by itself, and offers a support line to copy. A failed period leaves its stored figures unchanged. A sync that returned no usage says so without claiming that there is none.
- **Requests for people, licenses, mailboxes and groups.** Customers ask for a change in their Microsoft 365: give or take a license, add a person, block or allow sign-in, shared mailboxes with their members, and distribution groups with members and owners. Partner staff approve the request, make the change by hand in Microsoft's admin center, go through a short checklist and mark it as completed. STYRIMP changes nothing at Microsoft and needs no new permission.
- **The right "May request changes".** Off for everybody. A partner administrator gives it to single people who sign in with the customer's own account, also together with the approval. The pages stay hidden until **Change requests** is turned on in the customer's portal permissions. When access is paused, for example after a restore, everybody loses the right. Give it again after opening access.
- **Microsoft invoices in Billing.** STYRIMP can read the monthly invoices that Microsoft sends to you, with every line, and keeps them for 24 months. Off until a partner administrator turns it on. It uses the permission of the Azure cost sync.
- **Comparison with your own records.** For each subscription STYRIMP shows whether the billed amount matches its seats and price lists, differs, or cannot be checked, with the reason.
- **Unusual costs.** Customers whose charges or seats in a finished month were well above their usual level are listed as a hint.
- **Register many devices in one list.** **Register devices** on the Devices page opens one editable list. Type, scan, paste from Excel or drop a CSV, and see at once which rows need a correction. Create a device group in the same step.
- **Devices and Operations in the shared list style.** Search, filters, columns, sorting and selection work as in the other lists. One click opens the details of a device or operation at the side, with the result of every device.

### Changed

- STYRIMP shows administrator consent as **Not verified**. A sign-in attempt or request alone does not prove it.
- Lists and counts leave out accounts from another tenant than the customer's. Such an account stays visible in **People** as **Unknown**.
- Only partner administrators can open the details of a customer with its people.
- **Checkboxes follow the theme.** They look the same everywhere, in light and dark mode.
- A move whose result is unknown cannot be sent a second time. STYRIMP asks to check Operations and refresh the devices first.

### Before going back to an older version

- Remove the right from everybody and close open requests first. 0.4.17 and older pause customer access when they find the right in the access record.

## 0.4.17 · 30.12.2026

### Fixed

- **Updates work again on installations from April 2026.** Updating to 0.4.15 or 0.4.16 stopped at the database step with "This database needs a newer version of STYRIMP". Restoring a backup of such an installation stopped the same way. The check now recognizes the first database baseline, which these installations recorded twice. The failed update changed no data and went back to the previous version. If this happened to you, update to this version directly. Databases of a really newer version are still refused.

## 0.4.16 · 30.12.2026

### New

- **All three app registrations on one page.** **Settings > App registrations** (before: Client secrets) shows STYRIMP - MSP, STYRIMP - Partner Center and STYRIMP - Customer Portal with what each one does, its client ID, where its secret comes from, when it expires and when it last worked. Apps you already have keep their names in Entra.
- **Expiry dates for secrets from the installation.** Record or correct the date without changing the secret. Reminders start 30 days before. The installer asks for the dates and refuses nothing if you leave them empty.
- **A complete guide for each app.** From the first click in Entra to safe replacement of a secret and recovery over SSH, with diagrams. Start with [Register the apps](docs/APP-REGISTRATION.md).

## 0.4.15 · 30.12.2026

### New

- **Plan fewer seats or the end of a subscription for the next renewal.** In **Change seats** and **Cancel subscription**, choose **Now** or **At renewal** with its date. Fewer seats start at renewal unless you choose otherwise. The request waits in **Orders** until a partner administrator schedules it in Partner Center and chooses **Mark as scheduled**. STYRIMP changes nothing at Microsoft.
- **Reminders before the renewal.** Recipients of staff notifications get a mail seven days before the date, on the last day of the term, on the day itself, and once if the subscription no longer matches the request. Overview and the bell show the same.

### Changed

- **An older version refuses a newer database.** From this version on, STYRIMP stops with a clear message if the database, for example from a backup, has changes this version does not know.

## 0.4.14 · 30.12.2026

### Fixed

- **The customer search in the top bar is ready at once.** You can type as soon as the menu opens, and what you typed stays while the customers load.
- **Enter in the search never opens an older result.** With **Ctrl K**, Enter does nothing while the matching customers are still loading.
- **Price errors appear at the form.** If markup or prices cannot be saved, the reason is shown where you entered them.
- **A change after your sign-in has ended says so.** STYRIMP asks you to sign in again and never sends the change a second time.
- **Lists are shorter on narrow screens.** Values sit side by side, so more rows fit.
- **Dialogs and drawers return to the button you pressed,** in Safari too.

## 0.4.13 · 30.12.2026

### New

- **Compare seats between two months.** **Licenses > Subscriptions > Compare months** shows the seats per product, before and after. Customers see it in their portal too. STYRIMP keeps the last complete sync of each month for 24 months, starting with this version, and needs no additional Microsoft calls. A reading that is not complete says so instead of showing a change.
- **Suspend one guest.** In **Settings > Customer sign-in**, choose the number of guests beside a customer. Open a guest to suspend or reinstate them. Suspension stops their next request, even in an open session. Everyone else keeps their access. Nothing changes in Entra.

## 0.4.12 · 30.12.2026

### New

- **You get a mail when someone asks for access.** The recipients under **Settings > Notifications** hear about each new request from **Customer sign-in**, at most ten times a day per customer. Approved people get mail about their own requests at the address their organization confirms.
- **Close drawers with a click outside.** Click or tap beside a drawer, the alerts or the search to close it. Your place in the list stays. Drawers with changed input, a question or a running save stay open.
- **Platform updates show every step.** You see six steps, the measured download and the last confirmed step if the connection is lost. Release notes are formatted, and stay readable for the installed version. After a failure STYRIMP says whether the old version is back or the host needs help.

### Changed

- **Turn on customer sign-in before you send the consent link.** The page and the guides now follow this order, so the first administrator returns to a working portal.

### Fixed

- **An invalid app secret ends customer sessions cleanly.** People return to the sign-in page when their access runs out, instead of seeing errors.

## 0.4.11 · 30.12.2026

### Fixed

- **The Azure cost sync reads every answer Microsoft documents.** An export described as `compressedJSONLines` was refused with "The usage export could not be verified", for both billing periods. Every line is still checked, and nothing is saved from an export that does not pass.
- **You see why an Azure sync failed.** **Billing > Azure sync** names the billing period, the step and the reason. Stored estimates stay unchanged. An interrupted download continues with the same export.
- **No more warning about a paused license sync.** The bell and **Overview** warned about old figures although the sync is paused, because **Licenses** is turned off for the customer or the customer is not active. Failed and overdue syncs still show, now with what to do.

## 0.4.10 · 29.12.2026

### New

- **Subscriptions open faster.** The list under **Licenses** loads 50 rows at a time while you scroll. Search, filters, counts and order cover all subscriptions. Saved requests are checked even if their subscription is not on the screen yet.

### Fixed

- **Closing the search no longer takes the keyboard focus back** when you have already opened the menu.

## 0.4.9 · 29.12.2026

### New

- **Long lists open faster.** **Customers**, **Partner Center customers**, **FLYTIMP**, the **Orders** of a customer and the requests under **Azure subscriptions** load 50 rows at a time while you scroll. Search, filters, counts and order cover the full list. Partner Center is read once, not again for every search. If a page fails, your rows, search and filters stay.
- **Partner pages load only the customer you work on.** The customer menu and the search with Ctrl K look up customers when you open them.
- **You see how many guests are left.** **Settings > Customer sign-in** shows how many people of each customer still sign in through your directory. STYRIMP says plainly that it has not checked what else they can open there.

### Fixed

- **Better with a screen reader.** Every page has its own title in the browser tab, column headers are read without their width, and links to a customer name the customer. The categories above lists have more contrast in the light theme.

## 0.4.8 · 29.12.2026

### Before you update

- **Nothing changes for your guests by itself.** The new switch **New guests** is on after an update, as before. It is off only if a restore is still under review or some customers still wait in **Access recovery**, even after a manual pause. Turn it on again after the review if you need it. Turn it off in **Settings > Customer sign-in** if you want to approve new people in STYRIMP. In a new installation it is off.

### New

- **You decide whether new guests get in.** Until now, a guest of your directory with a customer role in Entra got access at the first sign-in, without approval in STYRIMP. With **New guests** off they are refused. Guests who already have access keep it, and approvals for customer sign-in are not affected. After a restore the switch is off.
- **FLYTIMP status is easier to read.** Connection, age of the saved report and whether the customer sees it are shown separately. Suspended customers and access pauses are taken into account.

## 0.4.7 · 29.12.2026

### New

- **Staff sign in at `/msp/login`.** With one host name and two application proxy apps, the proxy prompt now comes first. `/login` stays for customers and guests.
- **Sign-in leads back to the page you wanted.** Bookmarks and links from emails open that page instead of the overview.
- **Settings lists you can search.** Customer pricing, customer sign-in and the people of a customer have search, categories and columns like every other list. Prices are edited in a drawer.
- **The license catalogue loads as you scroll.** Read-only users see the list at full width without a cart.

### Fixed

- **People who cannot open the portal see why.** The page now says whether the person or the organisation is suspended, or whether access waits for a check after a restore. Unknown and revoked people get the same neutral answer as before.
- **Viewers no longer see buttons for changing devices.**
- **The menu stays complete when Portal modules cannot be loaded.** It looked as if every service were switched off.
- **Times in Settings and Billing say that they are Vienna time.**
- **An ended sign-in is no longer mistaken for missing data.** When a background request finds that the sign-in or the proxy session has ended, the console says so. What you typed stays on the page so that you can copy it.
- **Personal Microsoft accounts get a clear answer** when they try to open the customer portal.
- **A device move is less likely to register a device twice.** If Partner Center answers "too many requests" to a registration, STYRIMP now watches the device list for at least two minutes before it sends another one. If the device appears, it asks you to check it.
- **FLYTIMP status no longer shows "healthy" for old data.** An app last collected more than two days ago, or a report that STYRIMP read more than a day ago, counts as not confirmed.
- **Refused device changes say what to do next.**
- **Long device lists read Partner Center once.** The console loads devices in pages of 200 and read the whole list from Partner Center for every page. With 1,000 devices that was five full reads. All pages now come from the same read, so no device is missing or doubled when the list changes while it loads.
- **Overview shows software problems** and says when device totals are out of date.
- **Orders shows subscription names** instead of IDs, for every customer. A failed read can be retried.
- **The phone menu keeps the keyboard focus inside.** Approve and Reject stay visible while you review an access request.
- **A restore shows its progress and nothing else.** Database and check output goes to a private log and appears only if a step fails. The guide now says that customers stay paused until you lift the pause.
- **The first installation leaves fewer questions open.** The installer explains Docker in a container, how to check the credentials later and how to fetch the root certificate. `status.sh` lists each service. The guide covers outbound access, starting over and backup names in UTC.
- **Backups show the UTC stamp of their files** next to the Vienna time.
- **Setup goes straight to the right place.** **Find customers** opens the Partner Center list, the customer app dialog names the wrong field, and each customer has a finished consent link.
- **Overview asks the right person.** Customers are sent to their partner for services that only the partner can turn on. Partners no longer see a first sync for services that are not permitted.

## 0.4.6 · 29.12.2026

Coming from 0.4.4 or earlier? First read "Before you update" [in the notes of 0.4.5](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.6/CHANGELOG.md#045--29122026). Coming from 0.4.2 or earlier? Read [the notes of 0.4.3](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.6/CHANGELOG.md#043--29122026) as well.

### New

- **Set up the app for customer sign-in in the console.** **Settings > Customer sign-in** leads through the steps in Microsoft Entra and shows the redirect addresses to copy. STYRIMP checks the app ID and secret before it saves them encrypted. No restart and no change on the server is needed. The secret also appears under **Client secrets**, with a warning 30 days before it expires.
- **One Orders page for all customers that loads while you scroll.** Search, filters, numbers and export cover every request, not only the latest 500 finished ones.
- **Orders for every customer role** that may see licenses or Azure. People with Azure alone were sent to the Azure page before.
- **The customer portal can have its own address**, for example `portal.example.com`, while the console stays where it is. This is optional and set in [Settings > General](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.6/docs/INSTALL.md#optional-customer-host-name).

### Fixed

- Device names use the same font as the rest of the page.

## 0.4.5 · 29.12.2026

Coming from 0.4.2 or earlier? First read "Before you update" [in the notes of 0.4.3](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.5/CHANGELOG.md#043--29122026).

### Before you update

- **The partner console moves to `/msp`.** The customer portal stays at `/`. Old bookmarks and links in mails are forwarded. After the update you choose the customer in the top bar once again.
- **After a restore, customer access is now paused** until an administrator has checked it in **Settings > Customer sign-in > Access recovery**. A backup can be older than a suspension or a removed role. Your own staff can sign in at any time. [What to check](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.5/docs/INSTALL.md#restore-safely)
- If the backup inside this update takes more than six hours, customer access is paused in the same way. Open it there.

### New

- **Overview shows all customers** and, on a new installation, what is left to set up. Problems come first, then approvals, then dates.
- **Add customers from the Partner Center list** instead of typing a tenant ID. Each customer has one page with services, sync, prices and access.
- **FLYTIMP is connected in Settings > Integrations.** A customer sees its report only after you turn it on.
- **Customers can sign in with their own organization**, without a guest account. This is off until you [register the app for it](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.5/docs/APP-REGISTRATION.md#part-3-customer-portal-app-optional). Signing in opens nothing: a partner administrator approves every person and chooses the role. Existing guests keep their sign-in. It was tested with local copies of the Microsoft answers, not yet with a real customer tenant.

### Changed

- Long lists stay fast. Only the rows near the screen are drawn.

## 0.4.4 · 29.12.2026

Coming from 0.4.2 or earlier? First read "Before you update" [in the notes of 0.4.3](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.4/CHANGELOG.md#043--29122026).

### Fixed

- Azure subscriptions and other items billed by use no longer offer a seat change, and the API refuses one. Licenses, reservations and savings plans keep it. Nothing was ever sent to Microsoft.

### Changed

- [Getting started](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.4/docs/GETTING-STARTED.md) shows how to copy the backups to another computer, how to test a restore, how to bring the certificate to the server and where the switches of a customer are.
- Setup says where to find each Partner Center value.

## 0.4.3 · 29.12.2026

### Before you update

- **Do not restore a backup with version 0.4.2 or earlier.** Its `restore.sh` deletes the current database before it knows that the backup is complete, so a damaged backup can cost all data. Update first. If you cannot update, follow [Restore with 0.4.2 and earlier](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.3/docs/INSTALL.md#restore-with-042-and-earlier).
- **If you want to restore an older backup, copy all its files out of the `backups` folder first.** Every update makes a backup and removes the oldest ones beyond the number you keep.
- An update started in the console still uses the old backup and restore scripts for this one update. To use the new ones already now, [update manually](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.3/docs/INSTALL.md#update-manually).

### Fixed

- A restore checks the whole backup and loads it into a separate copy. The current data stays until the restored version has started. A restore that was interrupted, for example by a power cut, can be continued or undone.
- The restored version is first tested without background jobs or device changes.

### New

- Backups include checksums of the database, files and other archives, so a restore finds changed files. Older backups have none. Before restoring one, STYRIMP saves a copy of the current data.
- Setup checks the DNS name, the ports and the sign-in of both app registrations before it changes the server. It names a wrong tenant, app or secret and the next step. It cannot check consent, roles or Partner Center access, and it continues if Microsoft does not answer.
- New guides lead through [both app registrations](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.3/docs/APP-REGISTRATION.md) and to the [first customer](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.3/docs/GETTING-STARTED.md).

### Changed

- Sign-in and Partner Center problems say more clearly what is wrong and what to do.
- `update.sh` refuses a version older than the installed one.

## 0.4.2 · 29.12.2026

### New

- A [guest access guide](docs/GUEST-ISOLATION.md) includes three report-only policy templates for partner administrators. Sign-in is unchanged.

### Changed

- Customers in the partner console and Devices, Licenses > Subscriptions, Orders, Azure subscriptions and Azure requests in both portals have counted categories, removable filters and saved column layouts. Open a row for details. In Orders and Azure subscriptions the row shows the next step and the details show every action. Device selections survive filtering and can be exported separately. Customer details include both billing switches. Activity loads older events automatically.

## 0.4.1 · 29.12.2026

### New

- Public platform updates work without a GitHub token. Private forks can still use a read token in Settings > Platform updates.
- Partner administrators can enable automatic Azure costs sync in Billing. Billing > Azure shows provisional monthly estimates with a subscription filter and CSV export. License and Azure billing have independent portal switches and markups. Azure billing starts off for existing customers. Customers with access see only their own selling prices.
- Partner administrators can send signed activity events to webhook receivers from Settings > Notifications.
- Partner administrators can link FLYTIMP to see software deployment status on Overview and choose whether customers see it too.
- The sign-in page has new artwork that keeps its details visible across screen sizes.
- Overview, Licenses and billing estimates check for fresh inventory when opened or brought back into view. A completed license request also prompts a read of the customer's subscriptions.
- Customer administrators can turn portal modules off and back on for their organisation. Partner services continue unchanged.
- Partner administrators can download non-binding PDF estimates from Billing using the customer’s current selling prices.
- STYRIMP is licensed under AGPL-3.0-only. The sign-in page and the bottom of the menu link to the license and the source of the running version.

### Changed

- The console uses shared type and icons, remembers the desktop menu across tabs and returns keyboard focus when the phone menu closes.
- Products have neutral icons made for STYRIMP.
- Device and license inventories sync hourly. Recent reads are reused, and Partner Center throttling pauses automatic syncs.
- Activity records changes, failures and recoveries without repeating the same automatic sync every hour.
- Orders and request lists update every minute while visible and when the window regains focus.

### After the update

- STYRIMP 0.4.0 without a GitHub token cannot find this version by itself. Install it once as described in [Update manually](https://github.com/Rismondo-NET/STYRIMP/blob/v0.4.1/docs/INSTALL.md#update-manually). Later updates need no token.
- Customers that already see Billing keep License billing. Turn on Azure billing for each customer that may see Azure usage.

## 0.4.0 · 29.12.2026

### New

- Subscriptions show when they renew or end, and until when Microsoft allows a cancellation. Sort and filter by date.
- Overview warns 30 days before a subscription ends or a long term renews. A silenced warning returns for the next term.
- The cart says whether the cancellation period is still open before someone cancels or reduces seats, how many seats can still be returned, and until when. It blocks nothing.
- The subscription export has the cancellation deadline as its last column and follows the renewal filter.
- The integration API lists only the requests and activity since a given time with `since`.
- General settings links to the license texts of all included libraries.
- `npm run demo` opens the whole console with fictional data.

### Changed

- License requests are checked against the active price list of the customer's market. Without a readable list the request is saved and partners see "Offer not checked".
- Customers can look up products of their own market only.
- The sign-in page has a new tagline.
- New installations use the STYRIMP name for folders, settings, containers and backups. Existing installations keep their folder, data and settings. See [names in older installations](docs/INSTALL.md#names-in-older-installations).

### Fixed

- Restoring the encrypted client secrets no longer locks the sign-in out of them. In 0.2.0, sign-in failed after `restore.sh --client-secrets`.
- A data deletion that was interrupted at the very end also removes its maintenance records when it is repeated.
- After a failed build with an empty settings file, removal clears the way for a fresh installation.

### After the update

- Customers with Auto-sync off need one manual sync for complete renewal warnings.

## 0.2.0 · 28.12.2026

The first release under the STYRIMP name.

- Partner console and customer portal for devices, licenses, Azure, orders, billing estimates and activity.
- Roles for partner administrators, partner device operators and five customer roles.
- License and Azure requests with approval, manual completion, mail and history. Nothing is ordered at Microsoft.
- Autopilot registration, removal and moves. Off until an installation turns device changes on.
- Price list upload with markup and comparison of two lists.
- Guided installer with resume and removal, updates and backups from the console, certificate automation and an optional offline image bundle.
