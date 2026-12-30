# Set up STYRIMP - Partner Center

STYRIMP reads Partner Center with this app, on its own, without a signed-in person. It is required. Back to the [overview of all three apps](APP-REGISTRATION.md).

**Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant.

## What this app does

- Checks a customer's tenant ID before STYRIMP creates the customer.
- Reads customers, products, availability, subscriptions, Azure entitlements, device batches, devices and their jobs. The license and device syncs run every hour.
- Changes devices only when device changes are turned on in **Settings > General**. Orders and subscription changes stay blocked in every case.
- With the optional Microsoft Graph permission `PartnerBilling.Read.All`, reads Azure costs. See [Azure costs](AZURE-COSTS.md).

When it fails, new customers cannot be checked, syncs stop and data grows old. Sign-in keeps working, so you fix it in the console: see [Rotate the secret without downtime](#rotate-the-secret-without-downtime).

## Who does it

| Task | Who |
| --- | --- |
| Create the app in Partner Center **App management** | A global admin of the partner tenant, signed in to Partner Center. Microsoft documents this in [Set up API access](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center) |
| Account type | A CSP tenant that is a direct-bill partner or an indirect provider. An indirect reseller has no API access (same page) |
| Grant `PartnerBilling.Read.All`, only for Azure costs | Privileged Role Administrator or Global Administrator. A Cloud Application Administrator cannot grant Microsoft Graph application permissions ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)) |

Check the account type first. Without it nothing below works.

## Before you start

| You need | Why |
| --- | --- |
| The global admin account of the partner tenant | Only it opens **App management** |
| The tenant ID of STYRIMP - MSP | Both apps must be in the same partner directory |
| A safe place for the key and its expiry date | Microsoft shows the key once |

## Register the app

Microsoft documents one way to enable Partner Center API access: an app in Partner Center **App management**. Use it. **App management** creates the app in your partner directory in Entra. An app made only in Entra, without **App management**, is not documented for app-only access to Partner Center.

1. **Open App management.** Sign in to [Partner Center](https://partner.microsoft.com/dashboard) with the global admin account. Choose **Settings** (the gear), **Account settings**, then **App management**.

   You see a **Web app** section. If it is missing, the account or its role has no API access.

2. **Create the app.** Choose **Add new web app**.

   You see an **App ID**, an **Account ID** and a **Key**. Copy the **App ID** and the **Key** now. Microsoft shows the key once. The Account ID is not needed.

   If a web app already exists and you want to reuse it, choose **Add key** instead. STYRIMP then shares that app with whatever else uses it. A separate app is easier to rotate and to audit.

3. **Name it in Entra.** Open the [Microsoft Entra admin center](https://entra.microsoft.com/), **Entra ID > App registrations > All applications**, and search for the App ID. Open the app, then **Branding & properties**. Set **Name** to `STYRIMP - Partner Center` and choose **Save**.

   - Microsoft documents that **App management** creates a Microsoft Entra application, and that an app's name can change at any time.
   - The code implies: STYRIMP finds the app by its client ID only. Renaming changes nothing for STYRIMP.

4. **Note the tenant ID and the expiry.** On the app's **Overview**, copy **Directory (tenant) ID**. It must equal the tenant ID of STYRIMP - MSP. Open **Certificates & secrets > Client secrets** and note the date in **Expires** for the key from step 2.

   - Microsoft's Partner Center pages give no fixed lifetime for the key.
   - The code implies: the key is a client secret of this Entra app, because STYRIMP sends it to Entra's token endpoint like any client secret. Its expiry shows in Entra. Not confirmed by Microsoft for keys from **App management**.

5. **Optional: Azure costs.** In the same app open **API permissions > Add a permission > Microsoft Graph > Application permissions**. Select `PartnerBilling.Read.All` and choose **Add permissions**. Then a Privileged Role Administrator or Global Administrator chooses **Grant admin consent for <directory name>** and confirms with **Yes**.

   You see `PartnerBilling.Read.All` with **Type** Application and "Granted for <directory name>". Then follow [Azure costs](AZURE-COSTS.md) to turn on the sync.

## Permissions

| API | Permission | Type | Who consents | Why |
| --- | --- | --- | --- | --- |
| Partner Center | None in Entra | Application (app-only) | Nobody in Entra. **App management** registers the app with Partner Center | Customers, products, subscriptions, Azure entitlements, devices |
| Microsoft Graph | `PartnerBilling.Read.All` | Application | Privileged Role Administrator or Global Administrator, in the partner directory | Optional. Azure usage export for Azure costs |

Where each part belongs:

- **Partner Center:** STYRIMP asks Entra for a token for `https://api.partnercenter.microsoft.com/.default` with the app's key and no person. Microsoft documents that the delegated permission **Access Partner Center API** of the "Microsoft Partner Center" app is optional in the global instance, and that CSP partners can skip it through **App management** ([Partner Center authentication](https://learn.microsoft.com/partner-center/developer/partner-center-authentication)). STYRIMP uses no person, so it needs no delegated permission.
- **Microsoft Graph:** only `PartnerBilling.Read.All`, only for Azure costs. Microsoft documents it as the least privileged permission for the [partner billing export](https://learn.microsoft.com/graph/api/resources/partners-billing-api-overview). STYRIMP asks Graph for its own token, separate from the Partner Center token.
- **Check secret** asks for a Partner Center token and reads nothing.

**Microsoft documents** that not every Partner Center operation supports app-only access. Each Partner Center API page lists app only, app + user or both. [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id) and [Get a list of products (by customer)](https://learn.microsoft.com/partner-center/developer/get-a-list-of-products-by-customer) support app-only access. [Uploading devices to a new batch](https://learn.microsoft.com/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer) lists app + user. STYRIMP uses app-only access for every call. Device changes in particular are not confirmed this way. Leave them off until you have checked them.

## Enter it in STYRIMP

**First installation.** The installer asks:

| Question | Value |
| --- | --- |
| Partner tenant ID | **Directory (tenant) ID** from step 4. The installer proposes the tenant of STYRIMP - MSP. Keep it |
| Partner client ID | The **App ID** from step 2. It equals **Application (client) ID** in Entra |
| Partner secret | The **Key** from step 2 |
| Expiry date | The date from step 4, as DD.MM.YYYY. You may skip it. STYRIMP then asks you to record it |
| Device changes | `false`. Turn them on later in **Settings > General**, only when STYRIMP may change real devices |

**Later.** Open **Settings > App registrations > STYRIMP - Partner Center**.

- If the installation secret has no date, choose **Record expiry date**.
- To use a new key, choose **Replace secret**. See [Rotate the secret without downtime](#rotate-the-secret-without-downtime).

The client ID must differ from STYRIMP - MSP. The IDs can only be changed on the server.

<!-- Screenshot of the STYRIMP - Partner Center card on Settings > App registrations with fictional data, light and dark, goes here -->

## Check that it works

1. Open **Settings > App registrations > STYRIMP - Partner Center** and choose **Check secret**. This contacts Microsoft and changes nothing. **Secret accepted by Microsoft** then shows the time.
2. Add a first customer by tenant ID. STYRIMP checks it with Partner Center. A wrong key shows at once.
3. Wait for the next hourly sync, or start one. **Access worked** shows the last successful license or device sync with its time.
4. With Azure costs: **Access worked** shows the last successful Azure cost sync separately. Until then it says "Not seen yet". That line tells you whether the Graph permission works. The other line says nothing about it.

## Usual errors

| What you see | Cause | Fix |
| --- | --- | --- |
| No **App management** page in Partner Center | Wrong role or account type | Sign in as global admin of a direct-bill or indirect provider tenant |
| "Partner Center rejected the integration app" when you add a customer | The key is wrong or expired, the app is not in **App management**, or Partner Center refuses app-only access for this call | Check client ID and tenant ID against Entra. Choose **Check secret**. Create a new key and [replace it](#rotate-the-secret-without-downtime) |
| "Partner Center has no customer with this tenant ID" | The ID is not a customer of your account, or has no reseller relationship | Check the ID: [Find a customer's tenant ID](GETTING-STARTED.md#find-a-customers-tenant-id) |
| "Partner Center could not confirm this tenant right now" | Partner Center was busy or unreachable | Try again in a few minutes |
| STYRIMP says "Microsoft says this is not a valid secret for application …" | The value is not the key of this app | Copy the key again, or create a new one with **Add key** |
| STYRIMP says "This client secret has expired in Entra" | The key ran out | Create a new key and replace it |
| STYRIMP says "Application … was not found in tenant …" | Wrong client ID or tenant ID on the server | Compare with **Overview** in Entra |
| Azure cost sync: "Sync failed, missing permission" | `PartnerBilling.Read.All` is missing or has no admin consent | Do step 5. Consent can take a while to apply |
| Customer check works but a device action fails | Partner Center refuses app-only access for that call | Expected for some calls. Leave device changes off |

## Rotate the secret without downtime

Do this before the expiry date. STYRIMP reminds partner administrators from 30 days before a known date.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps: create a second secret, replace it in STYRIMP, wait until Access worked shows a new time, delete the old secret" src="images/secret-rotation-light.svg">
</picture>

1. **Create a second key.** In Partner Center **App management** choose **Add key** for this app. Copy it and note its expiry in Entra (**Certificates & secrets**). The old key stays valid.

   - Microsoft documents **Add key** for an existing web app.
   - The code implies: a **New client secret** in Entra under **Certificates & secrets** works the same, because STYRIMP only sends it to Entra. Not confirmed by Microsoft.
2. **Replace it in STYRIMP.** **Settings > App registrations > STYRIMP - Partner Center > Replace secret.** Paste the key and enter its expiry date. STYRIMP checks it with Microsoft first. If Microsoft refuses it, the old key stays in use. The client ID stays the same.
3. **See that access works.** Wait for the next license or device sync, or start one. **Access worked** must show a time after the replacement. With Azure costs, wait for an Azure cost sync too.
4. **Delete the old key** in Entra: **Certificates & secrets > Client secrets**, the row with the old expiry date, **Delete**.

The way back: as long as the old installation key exists, **Use installation secret** switches back to it after a check. After step 4 that way is gone.

## Recover over SSH

You rarely need this: sign-in does not depend on this app, so **Replace secret** in the console is the normal way. Use SSH only when the console is unreachable as well.

1. Create a new key as in step 1 above.
2. Connect to the STYRIMP server with an interactive SSH session and set the path:

   ```bash
   ROOT=/opt/styrimp   # the installation path, see "Start here" in INSTALL.md
   ```

3. Replace the key. Use the expiry date at 00:00 UTC.

   ```bash
   sudo "$ROOT/current/deploy/client-secrets.sh" replace PARTNER_CENTER_CLIENT_SECRET \
     --expires-at 2027-06-30T00:00:00Z --reason "Replace expired Partner Center key"
   ```

   The script asks for the key twice without showing it. STYRIMP checks it with Microsoft before it uses it and writes an audit event.

`clear PARTNER_CENTER_CLIENT_SECRET` returns to the installation key. Do this only if that key still exists and has not expired. [Recover over SSH when sign-in is unavailable](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) has the full reference.

## What only a live tenant can confirm

- That every call STYRIMP makes works with app-only access. Device changes in particular.
- That a key from **App management** shows its expiry under **Certificates & secrets** in Entra, and that a secret created in Entra works like an **App management** key.
- How long consent for `PartnerBilling.Read.All` takes to apply.
- Microsoft's exact labels in Partner Center and Entra.
