# Register the two apps

STYRIMP needs two app registrations in your partner directory. Do both before you install, except the redirect address (step 6 of part 1), which the installer prints.

| App | Used for | Installer questions |
| --- | --- | --- |
| Sign-in app | People sign in with it. It defines the roles | Sign-in tenant ID, Sign-in client ID, Sign-in secret |
| Partner Center app | STYRIMP reads customers, subscriptions and devices with it | Partner tenant ID, Partner client ID, Partner secret |

The two apps must have different client IDs. Both normally live in the same directory, so both tenant IDs are the same.

Each step says what you should see. **Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant. See [What only a live tenant can confirm](#what-only-a-live-tenant-can-confirm).

## Before you start

| You need | Why |
| --- | --- |
| The final DNS name and HTTPS port of the console | The redirect address is built from them. Format: `https://<name>/api/auth/callback/azure-ad`, with `:<port>` after the name if the port is not 443 |
| A role that can create apps, such as Application Administrator, and a Cloud Application Administrator or Global Administrator for consent and role assignment | Steps 1 to 11 of part 1 |
| A Global Administrator who is also a Partner Center administrator | Part 2 |
| A place to keep two secrets | A secret is shown once |

## Part 1: Sign-in app

Open the [Microsoft Entra admin center](https://entra.microsoft.com/) and select **Entra ID > App registrations**. Make sure the top-right menu shows your partner directory.

1. **Register the app.** Choose **New registration**.
   - **Name:** `STYRIMP`.
   - **Supported account types:** **Accounts in this organizational directory only (Single tenant)**. STYRIMP signs in only against your partner directory. Customer staff come in as guests (see [Customer staff](GETTING-STARTED.md#customer-staff)). A multitenant or personal-account choice is not used.
   - **Redirect URI:** you may leave it empty and add it in step 6.
   - Choose **Register**.

   You should see the **Overview** page. Copy **Application (client) ID** and **Directory (tenant) ID**.

   Source: [Register an application](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app).

2. **Set the Application ID URI.** Open **Expose an API**. Next to **Application ID URI**, choose **Add**. Accept `api://<client ID>` and choose **Save**.

   You should see the URI `api://` followed by the client ID. The URI must be exactly this form: the web server asks for `api://<client ID>/access_as_user`.

   Source: [Expose a web API](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis).

3. **Add the scope.** Still in **Expose an API**, choose **Add a scope**.

   | Field | Value |
   | --- | --- |
   | Scope name | `access_as_user` |
   | Who can consent | Admins and users |
   | Admin consent display name | Use STYRIMP |
   | Admin consent description | Sign in to STYRIMP and call its API as the signed-in user |
   | State | Enabled |

   Choose **Add scope**. You should see `api://<client ID>/access_as_user` under **Scopes defined by this API**.

4. **Check the token version.** Open **Manifest** and find `requestedAccessTokenVersion` (shown as `accessTokenAcceptedVersion` in the older manifest format).
   - Microsoft documents: `null` and `1` issue v1.0 access tokens, `2` issues v2.0 tokens. A new single-tenant registration normally has `null`.
   - The code implies: STYRIMP's API uses Microsoft.Identity.Web with default settings and does not pin a version. The library accepts both the client ID and `api://<client ID>` as audience, and the issuer forms of both versions. Leave the value unchanged. If you set it to `2`, it should work as well.

   Only a live sign-in confirms this. If the API answers 401 after a successful Microsoft sign-in, compare the token's `aud` claim with the client ID and `api://<client ID>`.

   Source: [Access tokens](https://learn.microsoft.com/entra/identity-platform/access-tokens#token-formats).

5. **Create the seven app roles.** Open **App roles** and choose **Create app role** once for each row. Set **Allowed member types** to **Users/Groups** for all of them, check **Do you want to enable this app role?** and choose **Apply**.

   | Display name | Value | Member type | Give it to |
   | --- | --- | --- | --- |
   | Partner Admin | `Partner.Admin` | Users/Groups | Your administrators. Full partner console |
   | Partner Device Operator | `Partner.DeviceOperator` | Users/Groups | Your staff who only handle devices |
   | Customer Viewer | `Customer.Viewer` | Users/Groups | Customer staff who only look |
   | Customer Device Operator | `Customer.DeviceOperator` | Users/Groups | Customer staff who upload, move and remove devices |
   | Customer License Manager | `Customer.LicenseManager` | Users/Groups | Customer staff who send license and Azure requests |
   | Customer Billing Reader | `Customer.BillingReader` | Users/Groups | Customer staff who read billing |
   | Customer Admin | `Customer.Admin` | Users/Groups | A customer's own administrator |

   The **Value** must match exactly. Use any description, for example "Can use STYRIMP as a partner administrator". [Role rights](API.md#request-context-and-role-model) lists what each role opens. Roles that allow only **Applications** cannot be given to people.

   You should see seven enabled roles. Source: [Add app roles](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps).

6. **Add the redirect address.** Open **Authentication > Add a platform > Web**. Enter the redirect address from [Before you start](#before-you-start). If the installer has already run, use the one it printed. Add a second one if you publish the console through an application proxy under another name. Leave the implicit grant boxes unchecked. Choose **Configure**.

   You should see the address under **Web > Redirect URIs**. Use **Web**, not **Single-page application**. The sign-in runs on the server and uses the secret.

7. **Add the permission.** Open **API permissions > Add a permission > My APIs**. Choose **STYRIMP**, then **Delegated permissions**, select `access_as_user` and choose **Add permissions**. Microsoft Graph `User.Read` may already be listed. Leave it.

   No Microsoft Graph permission is required for sign-in. The sign-in asks for `openid`, `profile`, `email` and `offline_access`, which need no consent setup.

8. **Grant admin consent.** On the same page choose **Grant admin consent for <directory name>** and confirm.

   You should see a green check and "Granted for <directory name>" next to every permission. Without it, sign-in stops at a Microsoft consent or permission message.

   Source: [Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent).

9. **Create the secret.** Open **Certificates & secrets > Client secrets > New client secret**. Enter a description and an expiry (Microsoft allows up to 24 months). Choose **Add**. Copy the **Value** now. Do not copy the **Secret ID**. Note the expiry date.

   You should see the Value once. After you leave the page Microsoft shows it only in part.

10. **Require assignment (recommended).** Open **Entra ID > Enterprise apps**, select **STYRIMP**, then **Properties**. Set **Assignment required?** to **Yes** and save. Then people without a role cannot sign in at all.

11. **Assign Partner.Admin to yourself.** In the same enterprise app open **Users and groups > Add user/group**. Select yourself, **Select a role > Partner Admin**, and choose **Assign**.

    You should see your account with the role Partner Admin. It reaches the console after your next sign-in. If you were signed in already, sign out and in again.

### Errors in part 1

| What you see | Cause | Solution |
| --- | --- | --- |
| Microsoft shows `AADSTS50011`, a reply address mismatch | The redirect address differs from the one the console uses | Copy the address the installer prints. Check the port, `https` and that nothing follows `azure-ad` |
| Microsoft asks for admin approval, or shows `AADSTS65001` | Step 7 or 8 is missing | Add the `access_as_user` permission and grant consent |
| Microsoft shows `AADSTS7000215`, a wrong secret | You copied the Secret ID, or the secret is wrong | Create a new secret and copy the **Value** |
| Microsoft shows `AADSTS7000222`, an expired secret | The secret ran out | Create a new one. [Replace it on the server](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) |
| Microsoft shows `AADSTS50105` or `AADSTS501051`, not assigned | Assignment is required and you have no assignment | Do step 11 |
| "Your account signed in but has no STYRIMP role" | No role in the token | Do step 11, then sign out and in |
| "An application role is not recognised" | A role **Value** is misspelled | Compare each value in step 5 |
| The console signs in and then fails with 401 | Wrong token audience or issuer | See step 4 |

Microsoft's own error text can change. Use it as a hint, not as a fixed code.

## Part 2: Partner Center app

STYRIMP reads Partner Center with its own app. Microsoft calls the place for it **App management** in Partner Center. This part needs the CSP account.

1. **Check who may do it.** Microsoft documents that you sign in to Partner Center as a **global admin** to open **App management**. If you cannot open the page, check your role first. Ask your Global Administrator who is also an administrator of the Partner Center account.

   Source: [Set up API access in Partner Center](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center).

2. **Open App management.** In [Partner Center](https://partner.microsoft.com/dashboard) choose **Settings** (the gear), **Account settings**, then **App management**.

   You should see a **Web app** section. If it is not there, you are not signed in with a sufficient role, or your account type has no API access.

3. **Register the app.** Choose **Add new web app**. You should see an **App ID**, an **Account ID** and a **Key**. This creates an Entra app registration in your partner directory and registers it with Partner Center. To reuse an app you already have, choose **Add key** instead.

   Copy the key (the secret) now. Microsoft shows it once. Note its expiry date.

   **Is registering required?** Microsoft documents it as the way to enable API access for the Partner Center API. An Entra app that was only created in Entra, without this step, is not known to Partner Center.

4. **Find the values for the installer.**

   | Installer question | Where it comes from |
   | --- | --- |
   | Partner tenant ID | The **Directory (tenant) ID** of the app. Open **Entra ID > App registrations**, find the app, read **Overview**. The installer proposes the sign-in tenant. Keep it if both apps are in one directory |
   | Partner client ID | The **App ID** from step 3 (the same as **Application (client) ID** in Entra) |
   | Partner secret | The **Key** from step 3 |

   The Account ID is not asked for.

5. **Leave device changes off.** In the installer, answer `false` to "Device changes". You turn them on later in **Settings > General**, only when STYRIMP may change real customers' devices.

### What Microsoft documents and what the code implies

| Point | Statement |
| --- | --- |
| Microsoft documents | Partner Center API access needs an app registered in **App management**. The same page documents app-only sign-in for the Partner Center API and the SDK |
| Microsoft documents | [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id) supports app-only authentication, and so does [Get a list of products (by customer)](https://learn.microsoft.com/partner-center/developer/get-a-list-of-products-by-customer) |
| Microsoft documents | Some operations, such as [uploading devices to a new batch](https://learn.microsoft.com/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer), list **app and user** authentication |
| The code implies | STYRIMP requests `https://api.partnercenter.microsoft.com/.default` with the app's secret only (no user). It reads customers, products, subscriptions, Azure entitlements and device batches this way |
| Not confirmed | App-only access for every call. Device changes in particular were not verified. Customer lookups can work while another call is refused |

STYRIMP does not promise that app-only access works for every call. Partner Center answers 401 or 403 when it refuses one. STYRIMP then says that the integration app was rejected.

### Errors in part 2

| What you see | Cause | Solution |
| --- | --- | --- |
| No **App management** page | Wrong role or account | Use a Global Administrator who is also a Partner Center administrator |
| "Partner Center rejected the integration app" when you add a customer | The secret is wrong or expired, the app is not registered in App management, or Partner Center refuses app-only access for this call | Check the three installer values against step 4. Create a new key in **App management** if needed. [Replace the secret](INSTALL.md#admin-client-secret-replacement) in **Settings > Client secrets** |
| "Partner Center has no customer with this tenant ID" | The ID is not a customer of your account, or has no reseller relationship | Check the ID against [Find a customer's tenant ID](GETTING-STARTED.md#find-a-customers-tenant-id) |
| "Partner Center could not confirm this tenant right now" | Partner Center was busy or not reachable | Try again after a few minutes |

## What only a live tenant can confirm

- That a registration created as above receives and accepts an access token (step 4 of part 1).
- The exact wording and error codes Microsoft shows.
- That guest users arrive with the claims STYRIMP reads. See [Customer staff](GETTING-STARTED.md#customer-staff).
- That the Partner Center app can make every call app-only.
- The exact labels in Partner Center and Entra, which Microsoft changes from time to time.
