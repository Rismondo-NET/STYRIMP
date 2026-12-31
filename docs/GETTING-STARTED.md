# Getting started

This guide takes you from an empty virtual machine to the first customer. Allow two to three hours the first time, most of it for the app registrations in Microsoft Entra ID and Partner Center. [Installation and operation](INSTALL.md) has every option and the recovery steps.

All pictures show fictional data. To click through the pages first, start the [demo](../README.md#try-it-without-a-tenant).

```mermaid
flowchart LR
  A[Prepare<br>Check VM, print addresses] --> B[Register<br>two apps]
  B --> C[Install<br>Guided setup]
  C --> D[Sign in<br>as Partner.Admin]
  D --> E[First use<br>backup, customer, prices, staff]
  E --> F[STYRIMP - Customer Portal for customer access<br>turn on sign-in, then send consent link]
  F --> G[Review each request<br>assign a role in STYRIMP]
```

## 1. Prepare

| You need | Details |
| --- | --- |
| A dedicated Linux VM | 2 CPUs, 4 GB memory, 20 GB disk. Ubuntu, Debian, Rocky Linux, AlmaLinux or RHEL in a [supported version](INSTALL.md#start-here) |
| Guest tools | systemd, OpenSSL 3, Python 3.9+ with Europe/Vienna time zone data, Bash and standard Linux tools |
| Outbound HTTPS | Allow Docker Hub, Microsoft Container Registry (mcr.microsoft.com), NuGet and npm, including their download hosts. Docker setup also needs download.docker.com and OS package mirrors. While it runs, STYRIMP needs login.microsoftonline.com, graph.microsoft.com and api.partnercenter.microsoft.com, and GitHub for updates. See [network requirements](INSTALL.md#start-here) |
| A DNS name | For example `console.example.org`, pointing to the VM. Setup uses it to print the redirect addresses |
| A certificate | From your certificate authority, for that name. For a test, STYRIMP can create its own. Copy the PEM chain and its unencrypted key, or the PFX, to the VM first, for example to `/root/`. The installer asks for the path |
| A Microsoft partner tenant | With administrators who can register apps and grant consent |
| A direct-bill CSP partner or indirect provider account | Partner Center API access needs it. Sign in to Partner Center with a Global Administrator account of that tenant. An indirect reseller does not qualify. Check this first |

A small Debian or Ubuntu system often lacks `sudo` and other tools these commands need. As root, install them first:

```bash
apt-get update && apt-get install -y sudo python3 openssl tzdata curl ca-certificates
```

Download the archive and checksum from [Releases](https://github.com/Rismondo-NET/STYRIMP/releases) to the VM. Replace X.Y.Z with the version. Stop if the checksum command does not say `OK`.

```bash
curl -fLO https://github.com/Rismondo-NET/STYRIMP/releases/download/vX.Y.Z/styrimp-X.Y.Z.tgz
curl -fLO https://github.com/Rismondo-NET/STYRIMP/releases/download/vX.Y.Z/styrimp-X.Y.Z.tgz.sha256
sha256sum --check styrimp-X.Y.Z.tgz.sha256 &&
  tar -xzf styrimp-X.Y.Z.tgz &&
  cd styrimp-X.Y.Z &&
  sudo ./deploy/install.sh --prepare
```

Fix every line that starts with `blocked`. On a VM missing Docker, add `--install-docker` here and in part 3. Setup waits for approval in part 3 before installing Docker. In a system container (LXC), run `sudo ./deploy/install-docker.sh` first, then the check again. The container needs nesting, and keyctl if it is unprivileged. If the script reports a problem with both on, update the host, restart the container and run the script again. It keeps an installed Docker and repeats the test. If local Docker still cannot run there, ask your hosting team for a dedicated Linux VM.

Enter the console DNS name. Setup asks for another port only if 443 or 80 is taken. For custom ports or additional host names, add `--advanced`. Keep the printed app registration sheet for part 2. Run `--prepare` again to correct an address and print a new sheet. No app credentials are needed.

These commands use `/opt/styrimp`. For another folder put `STYRIMP_INSTALL_ROOT=<folder>` right after `sudo` in every command, including `--prepare`. See [Installation and operation](INSTALL.md#start-here).

## 2. Register two apps

Follow [App registrations](APP-REGISTRATION.md). Set up [STYRIMP - MSP](APP-MSP.md) for partner directory members. Add `acct` to access tokens and assign `Partner.Admin` to an administrator. Create [STYRIMP - Partner Center](APP-PARTNER-CENTER.md) in Partner Center **App management**.

Customer access requires [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md). You can add it later. Request v2 access tokens with `acct` and `amr` for membership and MFA. Guests cannot sign in. Assign customer roles in STYRIMP.

For a new sign-in app, enter its client ID at the `--prepare` prompt and use the [two manifests](APP-REGISTRATION.md#new-app-manifests). For manual setup, copy the exact HTTPS Web addresses from the sheet. [Check the exposed scope, delegated list and consent](APP-REGISTRATION.md#sign-in-requirements) separately.

Keep these values ready for part 3. Copy each secret’s **Value** while it is visible. The Secret ID will not work.

| Value | Source | Installer question |
| --- | --- | --- |
| DNS name and HTTPS port | Your DNS administrator | Console DNS name, HTTPS port if occupied |
| Certificate chain and key, or PFX and password | Your certificate authority | Certificate mode and files |
| Tenant ID and client ID of STYRIMP - MSP | Its **Overview** in Entra | STYRIMP - MSP tenant ID, STYRIMP - MSP client ID |
| Secret of STYRIMP - MSP and its expiry date | **Certificates & secrets** in Entra | STYRIMP - MSP secret, STYRIMP - MSP expiry with `--advanced` |
| Client ID of STYRIMP - Partner Center | Partner Center **App management** | STYRIMP - Partner Center client ID |
| Secret of STYRIMP - Partner Center and its expiry date | Partner Center **App management**, date in Entra | STYRIMP - Partner Center secret, STYRIMP - Partner Center expiry with `--advanced` |

## 3. Install

From the same release folder, start guided setup. Add `--install-docker` if needed.

```bash
sudo ./deploy/install.sh
```

1. Press Enter to use your saved answers. Supply the certificate and the two apps. Both apps must be in the same partner directory. Setup checks each secret straight away. It cannot check the `acct` claim needed for staff sign-in. If consent is pending, press Enter to retry, type `later` to pause or `back` to edit the app. Use `--advanced` for expiry dates (DD.MM.YYYY) and other options, or record dates later in **Settings > App registrations**. STYRIMP warns 30 days before a known expiry date.
2. Compare the Web addresses in the summary with Entra. Type an item number to correct it, `cancel` to delete the saved answers, Ctrl+C to continue later or `install` to approve. Enter alone asks again.
3. After installation, copy `styrimp.env` from the installation folder to a safe place as described in [Copy backups to another computer](#copy-backups-to-another-computer). It holds the encryption key for stored secrets, and nothing else can recreate it. It also contains secrets in clear text, so protect the copy.

If setup stops, run the same command again. During the questions, setup saves your answers except secrets and their expiry dates. Press Enter to continue or type `restart` to start over. Supply secrets, their dates, the PFX password and any custom encryption key again. Once installation has saved its configuration, it resumes from the interrupted step.

## 4. Sign in

Open the console address printed by setup at `/msp/login` and choose **Sign in with Microsoft**. If the customer sign-in page offers **Partner staff**, that link takes you to the same staff page.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/sign-in-dark.png">
  <img alt="Sign-in page with the button Sign in with Microsoft" src="images/sign-in-light.png">
</picture>

| You see | Do this |
| --- | --- |
| A certificate warning | Stop. Check that the certificate covers the DNS name and that your computer trusts its issuer. With the installer's lab certificate, first follow [First sign-in and first task](INSTALL.md#first-sign-in-and-first-task): retrieve the public root and compare its fingerprint before you trust it |
| "Redirect URI mismatch" from Microsoft | Compare the redirect URI in Entra with the one printed by setup, including the port |
| Microsoft asks for admin approval or shows a consent message | Review the requested permissions and verify MSP consent ([step 5](APP-MSP.md#register-the-app)) |
| "Your account signed in but has no STYRIMP role" | Assign the role in Entra, sign out and sign in again. For the first administrator: **Enterprise apps > STYRIMP - MSP > Users and groups**, add your account with **Partner Admin**. The page shows these steps too |
| "Sign-in did not finish" | Try again. If it repeats, run `sudo ./deploy/status.sh` and compare the app registration with [the usual errors](APP-MSP.md#usual-errors) |

On **Overview**, partner administrators see **Finish setup**. It is the one list that takes you from this first sign-in to a customer in service. Each step shows what STYRIMP read, never what you clicked:

| Shown | Meaning |
| --- | --- |
| **Done** | STYRIMP found the evidence, for example a stored sync or a verified backup |
| **Waiting for** STYRIMP, Partner Center or a person at the customer | Nothing for you to do yet. The step says what it waits for |
| A button or link | The next thing for you. The one filled button is the first required step that is ready |
| **Could not check** | STYRIMP could not read it. The step says where to look |

The steps are **Connect Partner Center**, **Add your first customer**, **Choose what the customer may use**, **Sync permitted services**, **Let customer staff sign in**, **Approve the first request**, **Upload a price list** and **Back up the workspace**. The steps for the services, sign-in, approval and price list are optional and never keep the list open. Each link opens the exact page, and the page offers **Back to Overview**. Opening Overview itself only checks saved results.

The list closes once Partner Center has responded, one customer has been added and synced, and the host has a verified backup. Adding another customer does not restart setup, and an installation that already finished setup does not see it again. Overview then shows **Next steps** for what is still open: **Upload price list**, **Set markup**, **Turn on sign-in** and **Review requests**. A step appears only when STYRIMP could check it and it can be done. Choose **Hide next steps** to remove the panel in this browser. It returns when another step opens.

## 5. Turn on backups

Do this before the first real customer uses the system. Under **Settings > Backups**, turn on **Daily backup**, choose the time and how many backups to keep, and choose **Save settings**. Check that the page shows the schedule, then choose **Back up now** for the first one. **Finish setup** has the same **Back up now** button. It uses the settings you already saved, never changes them, and starts only when you choose it. The step turns to **Done** only when the host lists a verified backup. Then copy the backup to another computer and test a restore, as shown below.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/backups-dark.png">
  <img alt="Backups page with the daily schedule and the list of backups" src="images/backups-light.png">
</picture>

### Copy backups to another computer

Only root can read the backups. This packs all of them together with `styrimp.env` into one file that only you can read:

```bash
(umask 077; sudo tar -C /opt/styrimp -czf - styrimp.env backups > ~/styrimp-copy.tgz)
```

Copy the file to a protected place, for example with `scp`, and then delete it on the VM. It holds secrets in clear text and the key for all stored secrets.

### Test a restore

Test on the original server before adding real customers. STYRIMP is unavailable for a few minutes. Run `backup.sh` first to keep a copy of the current data. Restoring replaces it with the selected backup. File names use UTC, one or two hours behind Vienna time. Match the stamp under **Settings > Backups**.

**Customers stay paused after a restore.** Sign in as a partner administrator, open **Settings > Customer sign-in > Access recovery**, review each customer and choose **Lift pause**. Suspensions and revocations made after the backup stay in place if the access record contains them. STYRIMP keeps the stricter restrictions from the backup and the access record. For another server, follow [Restore safely](INSTALL.md#restore-safely) first.

```bash
sudo /opt/styrimp/current/deploy/backup.sh
sudo ls /opt/styrimp/backups          # note the UTC stamp in the newest file names
stamp=20260101-030000                 # replace with that date and time
sudo /opt/styrimp/current/deploy/restore.sh "/opt/styrimp/backups/styrimp-db-$stamp.dump" \
  "/opt/styrimp/backups/styrimp-storage-$stamp.tar.gz" \
  --client-secrets "/opt/styrimp/backups/styrimp-client-secrets-$stamp.tar.gz"
```

Type `restore` when asked. When the restore finishes, review access as described above. If the restore fails, STYRIMP goes back to the current data. If only the very last step fails, the restored data stays and the script asks you to run `sudo /opt/styrimp/current/deploy/restore.sh --recover`. [Restore safely](INSTALL.md#restore-safely) explains every step.

## 6. Add the first customer

Open **Customers** and choose **Add customer**. STYRIMP lists your customers from Partner Center and marks those already added and possible duplicates. Choose **Select**, then **Verify tenant**. Check the customer name, switch on **License billing** or **Azure billing** if the customer should see estimates, and choose **Add customer**. Nothing changes at Microsoft, and nobody gets portal access by this. STYRIMP then opens the new customer. For the **first** customer, STYRIMP starts the read of its devices by itself with the same read-only job that runs every hour, and the page says whether it was queued, is waiting, did not finish or cannot run. This is tried once. If it could not be queued completely, or STYRIMP cannot confirm it, the hourly sync reads the customer by itself, or you choose **Sync now**. Licenses are read the same way when that area is on for the customer. Nothing is ordered or changed at Microsoft. If background jobs are off, nothing starts: turn them on in **Settings > General** or choose **Sync now** on the customer. If Partner Center asks STYRIMP to wait, the page says until when and STYRIMP tries again by itself. New customers start with Devices only. Under **Portal permissions** switch on what the customer may use.

If the list cannot be read, choose **Enter tenant ID manually**. STYRIMP checks the ID with Partner Center too. If Partner Center rejects STYRIMP - Partner Center, the page says so. See [the usual errors](APP-PARTNER-CENTER.md#usual-errors).

### Label customers with tags

Tags are your own labels, for example a region, a contract or a status. Only partner administrators see them. Customers never do. In **Customers**, choose **Columns** and add **Tags** to see them in the list. Select a customer to open its details at the side, choose **Edit tags**, type a tag and press Enter (or choose **Add tag**), or choose one already in use. Choose **Save tags**. Up to 10 tags of 32 characters each. A tag spelled differently on another customer takes the existing spelling. Remove a tag in the same editor to undo it. A tag nobody uses disappears from the suggestions.

**Add filter > Tag** shows customers with any of up to five chosen tags, or **No tags**. Search also finds tags. **Export all matching** saves a CSV of the customers that match your search and filters, with the columns you chose.

### Find a customer's tenant ID

In [Partner Center](https://partner.microsoft.com/dashboard) open **Customers**, select the customer and open **Account**. The **Microsoft ID** is the tenant ID: a GUID such as `11111111-2222-3333-4444-555555555555`. Do not use the domain name. Source: [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id). The label can change.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/customers-dark.png">
  <img alt="Customers page with fictional customers, their devices, portal access and tags" src="images/customers-light.png">
</picture>

On the customer page, open **Sync with Partner Center** and choose **Sync now** for each permitted service. Devices have their own sync. Licenses and Azure share the subscription sync. Open **Licenses > Subscriptions** to check the results. The list shows seats, current term dates, auto-renew settings and cancellation deadlines. Partner administrators can add the filter **Return window open** to list the subscriptions that can still be cancelled or reduced, nearest deadline first. Overview and the bell name the ones that close within 48 hours (up to three, then "and N more"), with the deadline in Vienna time. The date is the one Microsoft stored at the last sync and says nothing about how many seats can be returned. Prepare a change for the subscription to read that number from Microsoft. The subscription filter requires a sync within 48 hours.

### Review customer alerts

On **Overview** and in the bell, **All customers** groups alerts by customer. The most urgent visible problem comes first. Choose **Silence alert** to hide a condition for yourself for one day, seven days or until it changes. Open **Silenced** and choose **Show again** to restore it.

License alerts show the inventory date in Vienna time. After six hours or a failed sync, the last recorded deadlines, term ends and suspensions stay visible with the date of the last complete sync. If the date is missing or in the future, the inventory is marked as not checked. A recorded return deadline stays visible until it passes or a complete sync changes it. Sync licenses before acting on an unconfirmed deadline. Only Microsoft can confirm whether any seats can still be returned.

Choose **Open license sync**, then **Sync now** and reload Overview. A complete sync clears conditions that no longer apply. Silencing a failed sync leaves the other alerts visible, including the first-sync prompt if no inventory has been saved. If a page has been open for a while, choose **Reload page** to check for newer data.

A manual sync counts even with Auto-sync off. Partners can still see saved alerts when a customer cannot use Licenses. If the customer uses only Azure, Overview prompts for the first subscription sync.

Open renewal requests still need a decision in **Orders**. Their dates come from the request. A completed request can still show a difference from an earlier check while STYRIMP checks the new inventory.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/subscriptions-dark.png">
  <img alt="Subscriptions with current term and cancellation deadline" src="images/subscriptions-light.png">
</picture>

### Compare monthly seats

In the console or customer portal, open **Licenses > Subscriptions > Compare months**.
Choose two months to see how active seats changed for each product. The first successful
sync starts history. A sync in a second month enables comparison. Earlier months stay
unavailable. The list covers 24 months, including the current month in Vienna.

Check the reading dates in Vienna time. The current month shows changes so far.
A warning marks a reading taken more than three days before month end. **Not present**
means the sync found no active subscription for that product. **Unknown** means a seat
count or product identity was unavailable. Totals appear only when all counts are known.
Azure plans and usage charges are excluded. The inventory does not mark trials separately, so active trial seats can count towards the total.

## 7. Set prices and open the store

A new customer starts with **Devices** and the billing reports you chose. The store shows prices after all of these:

1. Open **Settings > Region**. The default is Austria and EUR. The customer's country selects the price list. The currency applies to every customer and must be the one Microsoft bills you in. STYRIMP converts nothing. Otherwise customers see "Price on request".
2. Download the license price list for the customer's country from Partner Center (**Pricing**, new commerce, license-based) and upload it under **Settings > Price lists**. Check **Recent imports** and resolve any review before you rely on prices. [Price lists](PRICE-LISTS.md) explains the format.
3. Under **Settings > Markup and customers**, enter a license markup and choose **Save markup**. Enter 0 for no markup. Without a markup the store shows "Price on request" and says so with a link to this page.
4. In **Customers**, choose **Open customer** for the customer. Under **Portal permissions** switch on **Licenses** and **Store prices**. Under **Ordering and prices**, set **License requests** to **Approval required** so that you approve each request first.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/price-lists-dark.png">
  <img alt="Price lists page with the active list for each country" src="images/price-lists-light.png">
</picture>

To share a [non-binding quotation](PRICE-LISTS.md#quotations), enable prices
for the customer and save an estimate in **Billing → Licenses**. Review and
send it from **Billing → Quotations**. Customers answer in the portal.
An accepted quotation needs a separate staff action to create local requests.

In the license shop, select the star next to a license to keep it, and switch on
**Favourites** to show only those. Favourites are saved per person and customer, so
they follow you to every device. See [License shop](PRICE-LISTS.md#license-shop).

For optional [Azure costs](AZURE-COSTS.md), arrange consent for STYRIMP - Partner Center, enable **Billing > Azure sync** and select **Sync now**. Azure billing starts off for existing customers. Switch on **License billing** and **Azure billing** per customer under **Portal permissions**. Without an Azure markup, the license markup applies.

### Optional customer invoices

If you keep invoices in an accounting system, STYRIMP can show them read-only under **Billing > Customer invoices**.
A partner administrator sets up the connection in **Settings > Accounting**, links each customer's number and turns on
**Invoices** under **Portal permissions** for the customers who may see them. See [Customer invoices](ACCOUNTING.md).
STYRIMP issues no invoices and takes no payments.

### Optional software reporting

In FLYTIMP, open **Automation > API access & reviews**. Create a credential for this customer
only with **reporting:read** and **update-health:read**. In STYRIMP as a partner administrator,
open **Settings > Integrations > FLYTIMP** and choose the customer. Enter the HTTPS address,
credential and optional expiry date. Select **Test connection**, check the matched customer
and tenant ID, then **Save connection**. Select **Open portal access** and turn on
**Software deployment** to share the report. Changing the address or matched customer
turns sharing off. After unlinking, revoke the credential in FLYTIMP too.

## 8. Let customer staff in

### Organisation sign-in

1. Set up [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md). Keep the app, secret and expiry in **Settings > Customer sign-in**. Setup leaves each customer’s switch unchanged. An app configured at installation works without encrypted storage. Saving the app in the console requires encrypted storage. Open **Customers**, choose **Open customer** and turn on **Customer sign-in** above **Portal permissions**. For a new customer, this alone gives nobody access. People need approval and a role. When you turn sign-in back on, previously approved people regain access. With **Admins only**, members cannot consent themselves. Until the customer’s administrator consents, they see **Administrator approval needed**.
2. Check the tenant ID and app client ID. Choose **Copy consent link** (available only while sign-in is on) and send it to the customer’s administrator. After consent, ask each person to sign in with their own organisation account. They then see **Pending approval** with their account and organisation, which they can pass to you. STYRIMP emails you about a request only when **Settings > Notifications** has a mail server and a recipient. It never emails the person about your decision, so tell them to choose **Check again** or sign in again after you approve them. A person of a customer whose sign-in is off, or of an unknown organisation, sees **Access refused** and creates no request.
3. Choose **Manage access** to open requests for this customer. Verify the customer and the person, then assign a role and approve the request in STYRIMP. Check that the person sees only the permitted services.

**Administrator consent** reads **Not verified**. STYRIMP cannot verify tenant-wide consent from a returned link, a request or a sign-in. **Last sign-in attempt seen** includes people who authenticated to request access, even if they could not enter the portal. **Successful portal sign-in** reads **Not recorded**. STYRIMP cannot tell whether an attempt resulted in portal access. **Last request seen** shows when a recorded request was created. A restored restriction alone does not count as a request. Both times are historical, in Vienna time. They may belong to an earlier app because the records have no app ID.

The switch, the pending total, request lists and activity dates include only accounts of this customer's own tenant. In **People**, a provisioned account with a conflicting tenant appears as **Unknown**. Check the tenant and account link before changing access.

**People** lists accounts separately even when they share an email address. Former guest accounts show **No access**. Use **Settings > Customer sign-in > Former guest accounts** to [move each person](GUEST-ISOLATION.md). They cannot sign in until they use their organisation account and a partner administrator approves their role. Already approved organisation accounts keep their existing access.

If Overview reports a missing or unreadable app, check **Settings > Customer sign-in**. You can still turn off sign-in for a customer while you resolve the problem.

## 9. Handle a request

A customer adds a product or a change to the cart and submits it. It appears in **Orders**. Choose **Approve request**, place the order in Partner Center and choose **Mark completed**. STYRIMP does not order anything itself.

### Check assigned seats before a reduction

STYRIMP knows how many seats are purchased, not how many are assigned to people. When you
record or handle a seat reduction, you can enter that number from the Microsoft 365 admin
center. It is optional and only partner administrators see it.

- **New request:** enter **Assigned seats** in **Review and submit**. The date and time of the
  reading are filled in. Change them if you read the number earlier. The entry is not saved
  with your cart, so it is gone after a page reload.
- **Existing request:** open it in **Orders** and choose **Enter assigned seats**. While the
  request is open you can also correct or remove the entry. The reading time stays as it was
  until you change it or choose **Use current time**.

Enter the number for the subscription shown in the entry. If you only have one number for
several subscriptions of the same product, leave the field empty.

STYRIMP shows it beside the purchased seats and the requested total, labelled **entered by
staff**, and warns when the requested total is below it. The warning does not stop you.
Without an entry the request shows **Assigned seats not known**. A reading older than seven
days is marked, so read the number again before you order. An older request that does not
show whether it lowers or raises the seat count has no assigned seats entry.

Only one request can be open per license subscription, including changes at renewal.
Customers can withdraw a waiting request in **Orders**. After approval they must ask
their partner to close it because staff may already have placed the order.

If you marked a license request completed by mistake, open **Orders > Completed** and
choose **Reopen request** within 30 days. For a purchase, first check in Partner
Center that the order does not already exist. For a seat change, check the target
total before ordering. Explain why you are reopening the request. The customer sees the note
in Orders and receives no email. Check the current offer and subscription before
continuing. A confirmed change, a renewal date that has arrived or another open
or newer completed request on the subscription can prevent reopening.

If you cannot fulfil an approved license request, choose **Could not complete**.
Give the customer a reason and a next step. Find the closed request under **Rejected**.
For an old request stuck in progress or with unreadable history, a partner
administrator can check Partner Center and choose **Withdraw** in Orders.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/orders-dark.png">
  <img alt="Orders with requests to approve, reject or complete" src="images/orders-light.png">
</picture>

### Plan upcoming renewals

In the partner console, open **Licenses > Subscriptions > Add filter > Term end** and choose
30, 60 or 90 days. **Columns** lets you arrange the planner. **End of term** shows the
scheduled action and check time. STYRIMP shows the stored value first and checks the visible
rows again, up to 50 subscriptions at a time. Narrow the search for more. **Not checked**
means there is no stored value and the check was skipped or expired. Choose **Check again**
to refresh the visible rows. If Microsoft asks you to wait, the button becomes available
when the wait ends. Check **Unknown** in Partner Center.

**Seats last month** shows active seats, including trials, from the last complete sync
in the previous calendar month. It does not measure usage. **Not recorded** means no
reliable count was saved.

Follow **View open request** to Orders, or choose **Record renewal request** to review
the renewal date and current seats. Enter a lower total or choose **Cancellation**.
Only submitting records a request. Closing the dialog leaves the cart untouched.
Sync licenses first if the subscription was missing from the last successful sync or
that sync is over 48 hours old. Suspended customers show the open request status only.

### License reminders

In [Settings > Notifications](INSTALL.md#customer-request-email), partner administrators
can turn on **License reminders**. Both switches start off. With **Staff notifications**
on, each hourly check queues one summary of up to 20 new deadlines per staff recipient.
The earliest deadlines across customers come first. Any others stay eligible for the
next hourly check while they still apply. The email lists the customer, subscription,
dates and scheduled action when known. It contains no prices. Customers receive no summary.

- **Term ends and renewals** starts 8 to 60 days before the last day of the term
  (default 30), then repeats 7 days before, 1 day before and on that day in Vienna.
  Open renewal requests keep their separate reminders in Orders.
- **Return windows** gives notice 48 and 24 hours before the window closes.
  Check the available seats in Partner Center.

The hourly check needs an active customer, Licenses and Auto-sync on, and a successful
inventory no older than 48 hours. After a pause, only the current reminder goes out.
STYRIMP checks the dates, recipient and settings again before sending. If a sync
fails, the inventory gets too old or reminder settings change, verified deadlines
still go out. Other deadlines wait for a later check. Each hour STYRIMP can send
one additional summary of deferred reminders to staff who missed them. The nearest
deadline ready to send takes priority. If notifications or reminders are off,
delivery history explains why the summary is waiting. STYRIMP skips expired
deadlines and past stages. Removed recipients get no further mail.

In **Licenses > Subscriptions**, open a subscription with a recorded reminder.
Choose **Dismiss deadline** beside the date to stop further emails for that deadline
for all staff. The other deadline and future terms are unaffected. Choose **Restore
deadline** within 30 days to allow remaining reminders. This does not resend past
reminders or change personal alert preferences on Overview.

### Reduce seats or end a subscription at renewal

In **Licenses > Subscriptions**, choose **Request change** on the subscription. In the
request cart, set **Change type** to **Seat change** or **Cancellation** and check the
date beside **At renewal**. For a reduction, enter the new total in **Seats** with at least
one seat remaining. Choose **Now** for an immediate request. Then choose **Review and submit**.
If the date is unavailable, sync licenses and check for open requests in **Orders**.
With auto-renew off you can still request cancellation at renewal. Reducing seats at
renewal requires auto-renew to be on.

Partner administrators can open an active subscription under **Licenses > Subscriptions**
to check **End of term** and **Returnable seats**. The list shows the current term, the
auto-renew setting and, once read, the stored end of term with its time. **Unknown** means
you need to check in Partner Center.

STYRIMP reads the end of term by itself every hour for license subscriptions that end within
60 days, for customers with automatic license sync on. It reads up to 50 an hour and each
subscription at most once a day, so many subscriptions can take several hours. Opening a
subscription reads it again. The value also appears in the alerts for subscriptions due
within 30 days. It shows **Unknown** when the last read failed, is older than 48 hours or
belongs to an earlier term, and once the term's last day is over in Vienna, also on a page
that stays open. A list can say **Unknown** while an open drawer still shows a value it has
just read: STYRIMP could not save that value, so it only knows that the saved one is out of
date. The read changes nothing in Partner Center, and customers do not see it.

For cancellation at renewal, set the end of term to **Cancel** in Partner Center.
Switching off auto-renew alone can move an eligible subscription to a paid
[extended service term](https://learn.microsoft.com/partner-center/customers/extended-service-terms).
Microsoft bills it monthly at about 3% above the monthly rate, or 23% extra when
there is no monthly plan. The drawer shows **Cancels at term end** only when
Microsoft reports an explicit cancellation.

Staff can approve a renewal request in **Orders**. Check the subscription, seat count
and date in Partner Center, schedule the change there and then choose **Mark as scheduled**.
If auto-renew is off for a cancellation, confirm in a note that the end of term is set
to **Cancel**. Approval alone changes nothing at Microsoft. STYRIMP never carries out the change.

**Cannot be confirmed** means staff should refresh licenses. **Check needed** stays
visible even if a later sync matches. Check what is already scheduled before rejecting
or withdrawing the request, or add a note describing the schedule when completing it.

### Check an approved license change

In **Orders**, open a request marked **Already visible**. **Partner Center already shows
this change** means a sync after approval found the requested seat count or status.
Check the value and time before you choose **Mark completed**. For a renewal, the hint
appears only after the term ends. Add a note if the request needs review.

STYRIMP never marks a request completed for you. If the hint is missing, check Partner
Center before making a change. The last sync may be too old or the evidence unclear.

### Check a completed license change

In **Orders**, choose **Completed** and open the request. Staff see the **Partner Center check**
for changes to existing license subscriptions. STYRIMP checks the next successful sync
and reads the scheduled action for changes at renewal.

- **Matches at last check** shows when the schedule matched. STYRIMP keeps checking
  until renewal because the schedule can change. It then waits for the next license sync.
- **Not visible yet** means STYRIMP is waiting for evidence. Refresh licenses if the
  sync is out of date.
- **Ended, waiting for deletion** means Microsoft reports the subscription as
  disabled or expired. STYRIMP keeps checking each sync for deletion.
- **Differs** stays in Overview until a check matches. For example, a subscription
  requested for cancellation is still active the day after renewal. Check Partner
  Center. STYRIMP keeps checking even if staff complete another order.
- **Confirmed by Partner Center** means the change took effect. For a renewal,
  STYRIMP checks the new term and seat count or verifies deletion for the requested
  term. Only then does the customer see **Confirmed by Microsoft**.
- **Cannot be checked** means the records do not establish what happened.
  Check the subscription history in Partner Center.

### Request Microsoft 365 changes

A partner administrator can enable **Change requests** for one customer and explicitly grant
**May request changes** to a person with an approved customer sign-in and a customer role.
Both switches start off. If customer access is
paused, for example after a restore, everybody loses the permission. Give it again after opening access. Anyone with access can read
all requests for that customer. Requests are under **Change requests** in the customer portal and the partner console.

Enter the address and the requested change. Never include a password or other secret in a name,
note or decision. A new request waits for partner review. Its author can withdraw it while pending.
A rejection includes a reason. Approval alone changes nothing at Microsoft.
If a check shows that an approved change cannot be made safely, reject the request and
explain why. This frees the address or target for another request. Only confirm completion
after verifying the result in Microsoft 365.

Open a pending or approved request in the partner console to see how assigning or removing
a license, creating a user or blocking sign-in could affect the person. For an assignment,
the drawer shows purchased seats and the inventory time if the last sync is current.
Check free seats in Microsoft 365. For a sign-in block, STYRIMP warns if the address matches
the author or an approved customer administrator. If the last approved administrator matches,
make sure another administrator has access first.

STYRIMP also warns when it has no saved address for the author or an approved administrator.
Confirm the author's account with the customer if their address is missing. If an administrator's
address is missing, check in Microsoft 365 that another administrator will keep access.

In the partner console, **Manual steps** opens automatically for an approved request.
Expand it on other requests for reference. It shows where to go, what to check before
and after the change and how to undo it. Copy each value beside its label. The link opens
a Microsoft admin center in a new tab. **Check the tenant first.** The link does not
select the customer. Only act on an approved request.

For shared mailbox access, change only **Full Access**. Leave **Send As** and **Send on
Behalf** unchanged. For a distribution list, check whether the request concerns a member
or an owner. If you need to reverse a change, confirm approval first and check the result
again. Changing a request in STYRIMP cannot undo work in Microsoft 365.

**STYRIMP does not read the customer's directory.** A sign-in address can differ from an
address saved in STYRIMP. Even without a warning, verify the tenant, accounts and permissions
in Microsoft 365. Make the change manually and verify the result before marking it complete.
Never purchase seats to fulfil a request.
For a new account, arrange secure password handover separately. Keep shared mailbox sign-in
blocked and check licensing for storage, archive and hold. Leave at least one group owner.

## 10. Register Windows Autopilot devices

Open **Devices** for the customer and choose **Register devices**. If registration is unavailable,
check the customer’s module access, your role and the installation’s device write setting.
Choose a device group, or use **Device groups > Add devices** to start with a particular group.
**Create device group** creates a group with its first devices. Choose the name carefully because
you cannot rename it later.

- Use the exact serial number, manufacturer and model from the OEM, or choose hardware hash or
  Windows product ID under **Identify new rows by**. Different rows can use different methods.
- Press Tab to move across and Enter to scan the next device. Turn off **Reuse manufacturer and model**
  when new devices have different hardware.
- Paste cells from Excel or drop a CSV with column headings. A paste with headings appends new devices.
  Without headings, paste within a single identification method. The editor ignores Assigned User and shows a notice. **Templates** offers a CSV and a text-formatted
  Excel workbook. Copy cells from the workbook to the grid. CSV files can use commas, semicolons or tabs.
  Use UTF-8 for reliable import. Check leading zeros and exact spelling before submitting.
- **Expand** gives you more room. STYRIMP saves no draft. If you close the editor, switch customers or follow
  a link with unsent details, choose **Keep editing** to stay or **Discard details** to leave. Your browser
  may show its own warning when you go back, reload or close the tab. Signing out clears the form.
- Stay on the page while registration is sending. If you lose the connection or close the tab, check
  **Operations** and Partner Center before trying again.

Review the destination and resolve highlighted rows. **Complete** means the required fields are filled.
Register up to 5,000 devices in one request, with a final CSV of at most 10 MB. After acceptance,
open **Operations** to check each result. If the outcome is unknown, check both Operations and Partner
Center before unlocking the form. Sending the same devices again can duplicate a request.

### Find, move and check devices

Use **Assigned** or **Unassigned** to check profile assignment. **Add filter** narrows the list by
device group, identifier, manufacturer or model. **Columns** changes which fields you see. Open a row
to inspect the device and its source. A saved copy shows the last sync time. Refresh it before moving.

Scroll to reveal 50 more devices at a time. The header checkbox selects loaded rows. A selection can
include devices outside the current filter. Check **Show selected** before exporting, moving or removing
devices. **Export CSV** lets you choose the full filtered list or the current selection.

Choose **Move device** in the details or **Move selected** for up to 100 devices. Choose an existing
destination outside the source groups. Leave at least one device in each source group so STYRIMP
can try to return a device if registration fails. If you need a new destination, open **Device groups**
and choose **Create device group**. Register another device there first and wait for it to appear.

Review the destination and the re-registration risk.
A move removes devices before registering them again. If registration cannot be proven, confirm the
risk explicitly. Wait for a move to finish before removing devices separately from any group
it uses. Separate removals also require confirmation.

Open **Operations** to find recent registrations and moves. Select an operation to see individual
results. A finished check can include failures. Compare the number checked with the number registered
or moved. **Needs attention only** shows failed and unconfirmed devices, including failed restorations.
Active operations refresh automatically every ten seconds.

If a device goes missing before removal, the move stops. A move already past removal when you
upgraded may try once to recreate a missing group. If a device is missing, a return fails or a move
is unconfirmed, note the original group and check all groups and pending
requests in Partner Center. Wait for those requests to finish and check again. If the device is still
missing, ask an administrator to [restore its registration and profile](INSTALL.md#autopilot-move-recovery).

## Print a customer service report

As a partner administrator, open **Customers**, choose an active customer and select **Preview report**.
Choose one of the last 24 months and select **Preview report** again. Check the customer name and dates.
Optionally enter up to 200 characters in **Prepared by**. This line prints under the title and stays
in this browser tab for this customer and sign-in. Choose **Print or save PDF** and turn off browser
headers and footers to omit the console address. STYRIMP does not save or send a copy.

The current month covers the period to date in Vienna. Seat changes compare each product’s last
saved reading with the previous month. Missing or unreadable readings leave changes unknown.
The report lists only requests opened that month, with their current outcome. **Scheduled** means
a change was arranged for renewal. After that date the report says **Was scheduled for**.
Neither label confirms that Microsoft applied the change.

Devices show the latest count and successful changes recorded that month, including individual
successes in partly failed batches. If some results are uncertain, the affected action shows the
confirmed count with a warning, or **Unknown** if none were confirmed. Check for failed updates and
inventories older than 48 hours. Upcoming renewals and estimated totals use the latest inventory
and current prices. The customer’s portal settings control which sections and prices appear.
Azure excludes reservations and savings plans. Provisional usage does not count as billed usage.
The report is not an invoice.

## End service for a customer

As a partner administrator, choose **Customers > Open customer > End service**. Check the customer name before making any changes. **Refresh checks** reads saved records. It does not refresh Microsoft inventory.

1. **Finish first.** Resolve open orders, change requests and quotations. Check device operations with running or unknown results. Export requests and licenses. Review **Azure costs** and download any PDFs you need from **Customer invoices**. Check the last sync and term dates. If a check says **Unknown**, open its link. An old or incomplete list cannot tell you whether billing has stopped.
2. **Turn off in STYRIMP.** Review approved people and pending access requests. Revoke access that should stay closed, then review sign-in, permissions, ordering and automatic sync. Check webhooks, API credentials, FLYTIMP and the accounting number. A shared connection may serve other customers. Review the credential in FLYTIMP and the customer in your accounting system separately.
3. **Do at Microsoft.** Check subscriptions and renewals, Azure commitments, delegated administration and the reseller relationship. Ask the customer administrator to review the Customer Portal enterprise app and consent in their directory. Review old guests in the partner directory. **Confirm review** records who checked a step and when. **Undo confirmation** reverses that entry. Neither changes anything at Microsoft.
4. **Suspend customer** last. If immediate lockout is necessary, you can suspend with checks still open. Running device moves stop and skip the remaining devices. A device already removed may stay unregistered. Check its registration and deployment profile in Partner Center. Reactivating the customer does not resume a stopped move.

Portal access stops immediately. Staff can no longer process or export requests, work on quotations, view Azure cost reports or download customer invoices. The integration API blocks reads of this customer’s data. Automatic device and license syncs pause and webhooks skip this customer.

Suspension keeps records, approvals and settings. **Reactivate customer** can restore access and automatic processing. Revoked people stay blocked. Suspension does not cancel subscriptions, stop billing or remove consent. Azure costs and Microsoft invoice imports can still include late charges.

## Keep it running

| Task | Where |
| --- | --- |
| Update | **Settings > Platform updates**. Review the notes and confirm installation. STYRIMP backs up the database and tries the new version. Leave the page open through restart. Check the result and choose **Reload console** after success. [Details and updates without internet](INSTALL.md#platform-updates) |
| Go back after a successful update | There is no button for it. Install the older version on a new VM and restore the backup from before the update, as described in [Moving to another host](INSTALL.md#moving-to-another-host). Everything entered after that backup is lost |
| Restore a backup | On the server, as in [Test a restore](#test-a-restore) |
| Remove or start over | Run `sudo ./deploy/uninstall.sh` from the unpacked release. Reinstalling reuses the saved data. Add `--delete-data` only to erase live data after verifying your off-server backup. [Removal details](INSTALL.md#resume-inspect-and-remove) |
| Review security | **Settings > Security checks** lists app expiry dates, backups, mail encryption, API credentials and customer access. Open a row for the evidence and the next step. It covers this installation, not your customers' Microsoft tenants |
| Renew the certificate | **Settings > Certificate** or [on the server](INSTALL.md#certificates) |
| Replace a client secret | **Settings > App registrations**, without downtime: see the rotation section of [STYRIMP - MSP](APP-MSP.md#rotate-the-secret-without-downtime), [STYRIMP - Partner Center](APP-PARTNER-CENTER.md#rotate-the-secret-without-downtime) or [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md#rotate-the-secret-without-downtime). The console warns 30 days before a known expiry date. If no partner administrator can sign in, [recover over SSH](APP-MSP.md#recover-over-ssh) |
| Move to another server | [Moving to another host](INSTALL.md#moving-to-another-host) |

### Review security checks

As a partner administrator, open **Settings > Security checks**. This reviews the installation and local customer access.
It does not inspect Microsoft tenants. Choose a result or search for a check, then open a row for the evidence,
time, scope and a link to the next step. **Not known** means the available records cannot answer the question.
For example, a backup run older than 48 hours needs a fresh result. [Test a restore](#test-a-restore) separately.
Reload after making changes to see the new results.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/security-checks-dark.png">
  <img alt="Security checks page with the result and evidence of each check" src="images/security-checks-light.png">
</picture>

## If something does not work

1. Run `sudo /opt/styrimp/current/deploy/status.sh`. If setup never finished, run `sudo ./deploy/status.sh` in the unpacked release folder. It names the part that is not ready and prints no secrets.
2. An update was interrupted: `sudo ./deploy/update.sh --resume`.
3. Sign-in fails after a secret expired: [replace it on the server](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable).
4. Still stuck: [open an issue](https://github.com/Rismondo-NET/STYRIMP/issues/new/choose) without private data.

## Microsoft partner invoices

This optional import is for partner administrators reviewing Microsoft's charges
to the partner. It never issues customer invoices. It starts off. Enable it
separately from Azure costs under **Billing > Microsoft invoices**, as described
in [Microsoft invoices](PARTNER-INVOICES.md), or with the
[partner invoice API](API.md#microsoft-partner-invoices). Background jobs must run.
STYRIMP - Partner Center uses the same Graph application permission `PartnerBilling.Read.All` as
[Azure costs](AZURE-COSTS.md).

STYRIMP checks the [Partner Center invoice list](https://learn.microsoft.com/partner-center/developer/get-a-collection-of-invoices)
daily and works through the current UTC issue month and 23 previous months,
newest first. It shares one export slot with Azure usage. A Microsoft waiting
period still applies after switching off and on. Microsoft limits new commerce
reconciliation data on this endpoint to before 15.05.2025. It also describes
later invoices with deprecated reconciliation links. Later invoices are
probably listed, but live coverage is unverified. Compare the list with Partner Center. For a missing invoice, enter the number
and issue date from the statement. A manual import without a listed total is
available for inspection but remains unverified until the list confirms it.

Credit and adjustment notes are separate documents with their own dates.
A void note removes the previously imported invoice and its lines, with an
audit entry. Legacy recurring invoices are excluded. An unknown document
or a missing amendment prevents a complete monthly comparison.

The [reconciliation fields](https://learn.microsoft.com/partner-center/billing/modern-invoice-reconciliation-file)
include credits and repeated charges. STYRIMP checks all files and totals before
replacement. An invoice is verified only when the listed amount exactly matches
the exported total or subtotal. If only the amounts differ, STYRIMP can store the
invoice as **Not verified** and shows the difference. It replaces stored lines only
with lines that add up to the listed amount. See
[When the lines do not add up](PARTNER-INVOICES.md#when-the-lines-do-not-add-up).
Microsoft’s line amounts are preserved when subtotal plus tax
differs from total by at most 0.02. An empty, damaged, shorter or inconsistent
export leaves the previous data intact. Review failures in Partner Center.
Daily cleanup runs even with import disabled. It catches up one expired
issue month per day. If the application and database clocks disagree by
over an hour, correct the clocks to resume cleanup.

Compare amounts before tax, in the invoice currency. For a regular seat cycle
STYRIMP requires a matching subscription, opening-day seat observation,
purchase-month price, term, plan and currency. It truncates the per-seat
cost to cents before multiplication. A cent per source line is allowed.
A difference calls for review. Credits, promotions, ambiguous identifiers,
prorated changes without dated events and provisional Azure usage cannot
establish an independent final price. Review these in Partner Center.

The unusual-cost report compares each known customer's closed issue month with
the median of three consecutive prior months. A cost must rise by more than
50 percent of the absolute median and by more than 100 in that currency.
An increase of at least five seats uses the separate monthly inventory readings.
Review the charge types and contributing lines, including any one-time purchases.
Missing readings or incomplete months can suppress alerts. A clear report
does not guarantee that Microsoft listed every invoice.
