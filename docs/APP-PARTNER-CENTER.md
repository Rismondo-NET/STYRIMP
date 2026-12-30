# Set up STYRIMP - Partner Center

STYRIMP reads Partner Center with this app, on its own, without a signed-in person. It is required. Back to the [overview of all three apps](APP-REGISTRATION.md).

**Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant.

## What this app does

- Checks a customer's tenant ID before STYRIMP creates the customer.
- Reads customers, products, availability, subscriptions, Azure entitlements, device batches, devices and their jobs. The license and device syncs run every hour.
- Changes devices only when device changes are turned on in **Settings > General**. Orders and subscription changes stay blocked in every case.
- With the Microsoft Graph application permission `PartnerBilling.Read.All`, reads [Azure usage](AZURE-COSTS.md) or imports [Microsoft invoice lines](PARTNER-INVOICES.md). Both features are optional.

When it fails, new customers cannot be checked, syncs stop and data grows old. Sign-in keeps working, so you fix it in the console: see [Rotate the secret without downtime](#rotate-the-secret-without-downtime).

## Who does it

| Task | Who |
| --- | --- |
| Create the app in Partner Center **App management** | A global admin of the partner tenant, signed in to Partner Center. Microsoft documents this in [Set up API access](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center) |
| Account type | A CSP tenant that is a direct-bill partner or an indirect provider. An indirect reseller has no API access (same page) |
| Grant `PartnerBilling.Read.All`, only for Azure usage or the invoice import | Privileged Role Administrator or Global Administrator. A Cloud Application Administrator cannot grant Microsoft Graph application permissions ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)) |

Check the account type first. Without it nothing below works.

## Before you start

For a first installation, run `sudo ./deploy/install.sh --prepare` in the [unpacked release](INSTALL.md#install). The sheet lists this app without a redirect URI. Create it in Partner Center.

On an existing installation, open **Settings > App registrations** and choose **Show setup** on this app’s card for the values to copy. Use [Check manifest](APP-REGISTRATION.md#check-a-manifest) to compare a download from Entra before testing access.

| You need | Why |
| --- | --- |
| The global admin account of the partner tenant | Only it opens **App management** |
| The tenant ID of STYRIMP - MSP | Both apps must be in the same partner directory |
| A safe place for the key and its expiry date | Microsoft shows the key once |

## Register the app

Microsoft documents one way to enable Partner Center API access: an app in Partner Center **App management**. Use it. **App management** creates the app in your partner directory in Entra. An app made only in Entra, without **App management**, is not documented for app-only access to Partner Center.

1. **Open App management.** Sign in to [Partner Center](https://partner.microsoft.com/dashboard) with the global admin account. Choose **Settings** (the gear), **Account settings**, then **App management**.

   You see a **Web app** section. If it is missing, the account or its role has no API access.

2. **Create the app or a key.** Microsoft's page has two branches and promises no second web app:

   | What **App management** shows | What to do |
   | --- | --- |
   | No web app yet | Choose **Add new web app**. You see an **App ID**, an **Account ID** and a **Key**. Copy the App ID and the Key now. Microsoft shows the key once. The Account ID is not needed |
   | A web app already exists | It is shared: other integrations of your company may use it. Find out first who owns it and what else uses it, for example under **Enterprise apps > the app > Sign-in logs** in Entra, and agree with its owners. Next, before **Add key**, find the app in Entra as in step 3 and note which rows **Certificates & secrets > Client secrets** already lists. Then choose **Add key** for that app and copy the App ID and the new Key. Do not create a second app on a guess and do not touch existing keys |

   Then open the app in Entra under **Certificates & secrets > Client secrets** (see step 3). For a new web app the only row is STYRIMP's. For an existing app it is the row that was not there before **Add key**. Note its description and **Secret ID**. You need them to delete exactly this key later.

3. **Find it in Entra.** Open the [Microsoft Entra admin center](https://entra.microsoft.com/), **Entra ID > App registrations > All applications**, and search for the App ID.

   - For an app you just created for STYRIMP alone, you may set **Branding & properties > Name** to `STYRIMP - Partner Center`. Microsoft documents that **App management** creates a Microsoft Entra application, and that an app's name can change at any time.
   - Leave the name of a shared app as it is. Other people know it by that name.
   - The code implies: STYRIMP finds the app by its client ID only. The name changes nothing for STYRIMP.

4. **Note the tenant ID and the expiry.** On the app's **Overview**, copy **Directory (tenant) ID**. It must equal the tenant ID of STYRIMP - MSP. Under **Certificates & secrets > Client secrets**, note the date in **Expires** of STYRIMP's row from step 2.

   - Microsoft's Partner Center pages give no fixed lifetime for the key.
   - The code implies: the key is a client secret of this Entra app, because STYRIMP sends it to Entra's token endpoint like any client secret. Its expiry shows in Entra. Not confirmed by Microsoft for keys from **App management**.

5. **Optional: Azure usage and invoices.** Decide this first: `PartnerBilling.Read.All` lets the app read billing data of the **whole partner account**, including customers that are not in STYRIMP. Every integration that uses this app gets the same access. With a shared app, its owners must agree.

   Check existing grants first. If needed, add **API permissions > Add a permission > Microsoft Graph > Application permissions > PartnerBilling.Read.All**. Have a Privileged Role Administrator or Global Administrator review the full request in the partner directory.

   **Grant admin consent** applies the whole list and [removes unlisted tenant-wide grants](https://learn.microsoft.com/entra/identity/enterprise-apps/restore-permissions). First list every tenant-wide permission you need to keep. If any cannot be listed, stop and [grant only the billing role through Microsoft Graph](https://learn.microsoft.com/graph/api/serviceprincipal-post-approleassignedto?view=graph-rest-1.0).

   Verify **Type** Application and the grant under **Enterprise apps > Permissions**. Follow [Azure costs](AZURE-COSTS.md) or [Microsoft invoices](PARTNER-INVOICES.md) to enable and test each feature.

## Permissions

| API | Permission | Type | Who consents | Why |
| --- | --- | --- | --- | --- |
| Partner Center | None in Entra | Application (app-only) | Nobody in Entra. **App management** registers the app with Partner Center | Customers, products, subscriptions, Azure entitlements, devices |
| Microsoft Graph | `PartnerBilling.Read.All` | Application | Privileged Role Administrator or Global Administrator, in the partner directory | Optional. Azure usage export and Microsoft invoice import |

STYRIMP uses [client credentials](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-client-creds-grant-flow) only. It never signs in a person with this app.

- **Partner Center** uses `https://api.partnercenter.microsoft.com/.default`. The app and key come from [App management](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center). Adding delegated `user_impersonation` permissions cannot turn this into [App + User authentication](https://learn.microsoft.com/partner-center/developer/partner-center-authentication).
- **Microsoft Graph** uses a separate token for `https://graph.microsoft.com/.default`. Only [unbilled usage](https://learn.microsoft.com/graph/api/partners-billing-unbilledusage-export?view=graph-rest-1.0) and [billed reconciliation](https://learn.microsoft.com/graph/api/partners-billing-billedreconciliation-export?view=graph-rest-1.0) need the application permission above. A delegated grant does not work for this flow.
- **Price lists** require no app permission. [Upload the export manually](PRICE-LISTS.md) under **Settings > Price lists**. STYRIMP has no automatic download. Microsoft’s separate [price sheet API](https://learn.microsoft.com/partner-center/developer/get-a-price-sheet) requires App + User.
- **Check manifest** flags Web, SPA and mobile redirects, implicit grant, public client flows and an exposed API as recommendations. STYRIMP uses none of them. App management may have added them. Review with the owner before changing anything.
- **Check separately** lists [retired Azure AD Graph](https://learn.microsoft.com/graph/migrate-azure-ad-graph-overview) and other API entries. Do not copy these to Microsoft Graph. Check shared uses and provisioning with the owner using [Clean up an existing app](APP-REGISTRATION.md#clean-up-an-existing-app).
- **Check secret** requests an app token for Partner Center with the key and reads no data. It confirms that Microsoft accepts the key, not that any Partner Center call or the Graph permission works.

**Microsoft documents** that not every Partner Center operation supports app-only access. Each Partner Center API page lists app only, app + user or both. [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id) and [Get a list of products (by customer)](https://learn.microsoft.com/partner-center/developer/get-a-list-of-products-by-customer) support app-only access. [Uploading devices to a new batch](https://learn.microsoft.com/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer) lists app + user. STYRIMP uses app-only access for every call. Device changes in particular are not confirmed this way. Leave them off until you have checked them.

[Moving devices](GETTING-STARTED.md#find-move-and-check-devices) requires an existing destination and at least one device left in each source group. New moves never call the new-batch operation. An older move already past removal may try once to create its requested new destination if both groups are gone, or recreate its original group during return. Check Operations for the result.

## Enter it in STYRIMP

**First installation.** The installer asks:

| Question | Value |
| --- | --- |
| STYRIMP - Partner Center client ID | The **App ID** from step 2. It equals **Application (client) ID** in Entra |
| STYRIMP - Partner Center secret | The **Key** from step 2 |
| STYRIMP - Partner Center expiry with `--advanced` | The date from step 4, as DD.MM.YYYY. You may skip it. STYRIMP then shows "Record the expiry date" |

Setup uses the tenant of STYRIMP - MSP and leaves device changes off. Both are listed in the summary. Turn device changes on later in **Settings > General**, only when STYRIMP may change real devices.

**Later.** Open **Settings > App registrations > STYRIMP - Partner Center**.

- If the installation secret has no date, choose **Record expiry date**. After a replacement the same action is called **Correct expiry date**.
- To use a new key, choose **Replace secret**. See [Rotate the secret without downtime](#rotate-the-secret-without-downtime).

Use a distinct client ID for each app. To change this one later, [replace the app](#replace-the-app) in the console.

## Check that it works

1. Open **Settings > App registrations > STYRIMP - Partner Center** and choose **Check secret**. STYRIMP requests an app token for Partner Center and reads no data. It changes nothing. **Secret accepted by Microsoft** then shows the time.
2. Add a first customer by tenant ID. STYRIMP checks it with Partner Center. A wrong key shows at once.
3. Wait for the next hourly sync, or choose **Sync now** for a customer. Reload **Settings > App registrations**. **Last license or device sync** shows the latest successful license sync or the newest sync time on a stored device. An empty device inventory has no device time.
4. With Azure costs: **Last Azure cost sync** shows the last successful Azure cost sync. Until then it says "Not seen yet". That line tells you whether the Graph permission works. **Last license or device sync** says nothing about it.

## Usual errors

| What you see | Cause | Fix |
| --- | --- | --- |
| No **App management** page in Partner Center | Wrong role or account type | Sign in as global admin of a direct-bill or indirect provider tenant |
| "Partner Center rejected STYRIMP - Partner Center" when you add a customer | The key is wrong or expired, the app is not in **App management**, or Partner Center refuses app-only access for this call | Check client ID and tenant ID against Entra. Choose **Check secret**. Create a new key and [replace it](#rotate-the-secret-without-downtime) |
| "Partner Center has no customer with this tenant ID" | The ID is not a customer of your account, or has no reseller relationship | Check the ID: [Find a customer's tenant ID](GETTING-STARTED.md#find-a-customers-tenant-id) |
| "Partner Center could not confirm this tenant right now" | Partner Center was busy or unreachable | Try again in a few minutes |
| "Partner Center is busy. Try again in about 2 minutes." | Partner Center asked STYRIMP to pause. A page waits at most 10 seconds and sends nothing more before the time shown | Wait for the time shown. The button to try again stays locked until then. Automatic syncs and device operations wait as before |
| STYRIMP says "Microsoft says this is not a valid secret for application …" | The value is not the key of this app | Copy the key again, or create a new one with **Add key** |
| STYRIMP says "This client secret has expired in Entra" | The key ran out | Create a new key and replace it |
| STYRIMP says "Application … was not found in tenant …" | Wrong client ID or tenant ID on the server | Compare with **Overview** in Entra |
| Azure cost sync: "Sync failed, missing permission" | `PartnerBilling.Read.All` is missing or has no admin consent | Do step 5. Consent can take a while to apply |
| Customer check works but a device action fails | Partner Center refuses app-only access for that call | Expected for some calls. Leave device changes off |

## Rotate the secret without downtime

Do this before the expiry date. STYRIMP reminds partner administrators from 30 days before a known date.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps: create a second secret, replace it in STYRIMP, check a new sign-in or sync after the replacement, delete the old secret" src="images/secret-rotation-light.svg">
</picture>

1. **Create a second key.** First note which rows the app lists in Entra under **Certificates & secrets > Client secrets**. Then choose **Add key** for this app in Partner Center **App management** and copy the key. In Entra, note the description, Secret ID and expiry of the row that is new, as in step 2 of [Register the app](#register-the-app). The old key stays valid.

   - Microsoft documents **Add key** for an existing web app.
   - The code implies: a **New client secret** in Entra under **Certificates & secrets** works the same, because STYRIMP only sends it to Entra. Not confirmed by Microsoft.
2. **Replace it in STYRIMP.** **Settings > App registrations > STYRIMP - Partner Center > Replace secret.** Paste the key and enter its expiry date. STYRIMP checks it with Microsoft first. If Microsoft refuses it, the old key stays in use. The client ID stays the same.
3. **See that access works.** Wait for the next license or device sync, or choose **Sync now** for a customer. Then reload the page. Wait until **Last license or device sync** shows a time. If you use Azure costs, wait for a time under **Last Azure cost sync** too.
4. **Delete the old key** in Entra, only after step 3 worked: **Certificates & secrets > Client secrets**, the row whose description and Secret ID you noted for STYRIMP's old key, **Delete**. Never delete a row you cannot identify for certain. In a shared app other integrations depend on their own keys. If in doubt, leave the old key to expire.

On the original app, as long as the old installation key exists, **Use installation secret** switches back to it after a check. After step 4 that way is gone.

## Replace the app

Follow [Replace an app](APP-REGISTRATION.md#replace-an-app) with a new web app from **App management**. STYRIMP requests a Partner Center token and reads one small page of customers. If Azure costs or invoices are on, it also requests a Microsoft Graph token. That alone cannot establish billing access. Device write permissions remain **Not verified**.

Review the customer count, enabled syncs and device operations. A running operation blocks switching in either direction. STYRIMP checks again immediately before the switch. An upload or removal request without a recorded outcome counts as running for one hour. Older unresolved requests, manually tracked uploads and legacy imports count as unknown and do not block. Check those devices in Partner Center before you finish the replacement.

Syncs, device changes, Azure costs, invoices and directory checks use the new app. Verify a fresh license or device sync and any billing reads you use before finishing. Keep the previous app working until then.

## Recover over SSH

You rarely need this: sign-in does not depend on this app, so **Replace secret** in the console is the normal way. Use SSH only when the console is unreachable as well.

1. Create a new key as in step 1 of [Rotate the secret without downtime](#rotate-the-secret-without-downtime).
2. Connect to the STYRIMP server with an interactive SSH session and set the path. The commands pass it to the script as `STYRIMP_INSTALL_ROOT`, otherwise it picks the standard folder:

   ```bash
   ROOT=/opt/styrimp   # the installation path, see "Start here" in INSTALL.md
   ```

3. Replace the key. Use the expiry date at 00:00 UTC.

   ```bash
   sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" replace PARTNER_CENTER_CLIENT_SECRET \
     --expires-at 2027-06-30T00:00:00Z --reason "Replace expired Partner Center key"
   ```

   The script asks for the key twice without showing it. STYRIMP checks it with Microsoft before it uses it and writes an audit event.

For a replacement app, use `review` then `back PARTNER_CENTER_CLIENT_SECRET` with the reported `--revision` to check and restore its previous pair. `clear-app PARTNER_CENTER_CLIENT_SECRET` removes only the replacement and restores the original app and any saved key. `clear PARTNER_CENTER_CLIENT_SECRET` removes the saved key and returns to the installation key only when no replacement exists. Do this only if that key still exists and has not expired. [What each clear removes](APP-MSP.md#what-each-clear-removes) lists every variant. `clear all` also removes the saved STYRIMP - Customer Portal app. [Recover over SSH when sign-in is unavailable](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) has the full reference.

## What only a live tenant can confirm

- That every call STYRIMP makes works with app-only access. Device changes in particular.
- That a key from **App management** shows its expiry under **Certificates & secrets** in Entra, and that a secret created in Entra works like an **App management** key.
- How long consent for `PartnerBilling.Read.All` takes to apply.
- Microsoft's exact labels in Partner Center and Entra.
