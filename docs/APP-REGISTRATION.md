# Register the apps

STYRIMP needs two app registrations in your partner directory: a sign-in app that carries roles for staff and guests, and a Partner Center app that STYRIMP uses to read customers, subscriptions and devices. Do both before you install. The two must have different client IDs. Create both in the same partner directory, so both tenant IDs are the same. STYRIMP compares them to recognize your staff.

We recommend a third, optional app for customers. They sign in with their own organisation account and receive a role after approval in STYRIMP. The older guest option remains available. See [Part 3](#part-3-customer-portal-app-optional). You can add it at any time.

Each step says what you should see. **Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant. See [What only a live tenant can confirm](#what-only-a-live-tenant-can-confirm).

## Before you start

| You need | Why |
| --- | --- |
| The final DNS name and HTTPS port of the console | The redirect address is built from them: `https://<name>/api/auth/callback/azure-ad`, with `:<port>` after the name if the port is not 443 |
| At least a Cloud Application Administrator in the partner directory | Registers the apps, grants consent and assigns roles in part 1 |
| A direct-bill CSP partner or indirect provider account, and a Global Administrator of that tenant | Part 2. Microsoft documents both for [Partner Center API access](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center) |
| A place to keep two secrets and their expiry dates | A secret is shown once |

## Part 1: Sign-in app

Open the [Microsoft Entra admin center](https://entra.microsoft.com/) and select **Entra ID > App registrations**. Make sure the top-right menu shows your partner directory.

1. **Register the app.** Choose **New registration**.
   - **Name:** `STYRIMP`.
   - **Supported account types:** **Single tenant only - <your tenant>** (older portals: **Accounts in this organizational directory only**). The staff app signs in only against your partner directory. Customers use the separate app from part 3, or come in as guests (see [Customer staff](GETTING-STARTED.md#8-let-customer-staff-in)). A multitenant or personal-account choice is not used.
   - **Redirect URI:** leave it empty. You add it in step 6.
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
   | Who can consent | Admins only |
   | Admin consent display name | Use STYRIMP |
   | Admin consent description | Sign in to STYRIMP and call its API as the signed-in user |
   | State | Enabled |

   Admins only means you grant consent once in step 8, so users never see a consent prompt. Choose **Add scope**. You should see `api://<client ID>/access_as_user` under **Scopes defined by this API**.

4. **Check the token version.** Open **Manifest** and find `requestedAccessTokenVersion` (`accessTokenAcceptedVersion` in the older manifest format). Note the value. Leave it unchanged.
   - Microsoft documents: `null` and `1` issue v1.0 access tokens, `2` issues v2.0 tokens. It does not state which value every new registration starts with, so read it.
   - The code implies: STYRIMP's API uses Microsoft.Identity.Web with default settings and pins no version. In that library's source, a v1.0 token must have the audience `api://<client ID>` and a v2.0 token the bare client ID. Both are what Entra issues for the scope from step 3.

   Only a live sign-in confirms this. If the API answers 401 after a successful Microsoft sign-in, compare the token's `ver` and `aud` claims with that mapping.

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

6. **Add the redirect address.** Open **Authentication**. On the **Redirect URI configuration** tab choose **Add Redirect URI**, then **Web**. Enter the redirect address from [Before you start](#before-you-start). Add a second one if you publish the console through an application proxy under another name. Leave the implicit grant boxes unchecked. Choose **Configure**.

   You should see the address under **Web**. Use **Web**, not **Single-page application**: the sign-in runs on the server and uses the secret. When the installer later prints its redirect URI, compare it with this one.

   Source: [Add a redirect URI](https://learn.microsoft.com/entra/identity-platform/how-to-add-redirect-uri).

7. **Add the permission.** Open **API permissions > Add a permission > My APIs**. Choose **STYRIMP**, then **Delegated permissions**, select `access_as_user` and choose **Add permissions**.

   STYRIMP uses one registration for the web app and the API, so the app requests a permission on itself. Microsoft's [guide for API access](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-access-web-apis) describes separate registrations for client and API. This step is STYRIMP's configuration, derived from the scope it requests. It was not checked in a live tenant.

   The sign-in also asks for the built-in OpenID Connect scopes `openid`, `profile`, `email` and `offline_access`. They need no setup here, and no Microsoft Graph permission is required. Source: [OpenID Connect scopes](https://learn.microsoft.com/entra/identity-platform/scopes-oidc).

8. **Grant admin consent.** On the same page choose **Grant admin consent for <directory name>** and confirm.

   You should see a green check and "Granted for <directory name>" next to every permission. Without it, sign-in stops at a Microsoft consent or permission message.

   Source: [Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent).

9. **Create the secret.** Open **Certificates & secrets > Client secrets > New client secret**. Enter a description and an expiry. Microsoft limits a secret to 24 months and recommends less than 12. See [Add credentials](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app#add-credentials). Choose **Add**. Copy the **Value** now. Do not copy the **Secret ID**. Note the expiry date. The installer does not ask for it and STYRIMP does not warn about it, so set a reminder yourself (see [Replace a client secret](GETTING-STARTED.md#keep-it-running)).

   You should see the Value once. After you leave the page Microsoft shows it only in part.

10. **Require assignment (recommended).** Open **Entra ID > Enterprise apps**, select **STYRIMP**, then **Properties**. Set **Assignment required?** to **Yes** and save. Then people without an assignment cannot sign in. Global Administrators are exempt from this setting, but STYRIMP still needs a role in their token. Users can no longer consent for themselves, which is why step 8 matters. Source: [Restrict an app to a set of users](https://learn.microsoft.com/entra/identity-platform/howto-restrict-your-app-to-a-set-of-users).

11. **Assign Partner.Admin to yourself.** In the same enterprise app open **Users and groups > Add user/group**. Select yourself, **Select a role > Partner Admin**, and choose **Assign**.

    You should see your account with the role Partner Admin. It reaches the console after your next sign-in. If you were signed in already, sign out and in again.

### Errors in part 1

| What you see | Cause | Solution |
| --- | --- | --- |
| Microsoft shows `AADSTS50011`, a reply address mismatch | The redirect address differs from the one the console uses | Copy the address the installer prints. Check the port, `https` and that nothing follows `azure-ad` |
| Microsoft asks for admin approval, or shows `AADSTS65001` | Step 7 or 8 is missing | Add the `access_as_user` permission and grant consent |
| Microsoft shows `AADSTS7000215`, a wrong secret | You copied the Secret ID, or the secret is wrong | Create a new secret and copy the **Value**. If STYRIMP is already installed, [replace it on the server](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) |
| Microsoft shows `AADSTS7000222`, an expired secret | The secret ran out | Create a new one. [Replace it on the server](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) |
| Microsoft shows `AADSTS50105`, the user is not assigned | Assignment is required and you have no assignment | Do step 11. [Microsoft's page](https://learn.microsoft.com/troubleshoot/entra/entra-id/app-integration/error-code-aadsts50105-user-not-assigned-role) |
| "Your account signed in but has no STYRIMP role" | The token has no role, or a role STYRIMP does not know | Do step 11, then sign out and in. Check every role assigned to the account: the value must match step 5, including capitalization, and a role from an older setup also counts |
| The console signs in and then fails with 401 | Wrong token audience or issuer | See step 4 |

Microsoft's own error text can change. Use it as a hint, not as a fixed code.

## Part 2: Partner Center app

STYRIMP reads Partner Center with its own app. Microsoft calls the place for it **App management** in Partner Center. This part needs the CSP account.

1. **Check who may do it.** Microsoft documents a direct-bill CSP partner or indirect provider account, and signing in to Partner Center with a **global admin** account for it. An indirect reseller does not have this access, so check before you prepare anything else.

   Source: [Set up API access in Partner Center](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center).

2. **Open App management.** In [Partner Center](https://partner.microsoft.com/dashboard) choose **Settings** (the gear), **Account settings**, then **App management**.

   You should see a **Web app** section. If it is not there, you are not signed in with a sufficient role, or your account type has no API access.

3. **Register the app.** Choose **Add new web app**. You should see an **App ID**, an **Account ID** and a **Key**. To reuse an existing Partner Center web app, choose **Add key** instead.

   Copy the key (the secret) now. Microsoft shows it once. Record the expiry shown for the key, because Microsoft's pages give no fixed lifetime for it.

   Microsoft documents this registration as the way to enable API access. Source: [Partner Center authentication](https://learn.microsoft.com/partner-center/developer/partner-center-authentication).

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
| Microsoft documents | Partner Center API access is enabled with an app in **App management**, and the authentication page documents app-only sign-in for the Partner Center API and the SDK |
| Microsoft documents | [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id) supports app-only authentication, and so does [Get a list of products (by customer)](https://learn.microsoft.com/partner-center/developer/get-a-list-of-products-by-customer) |
| Microsoft documents | Some operations, such as [uploading devices to a new batch](https://learn.microsoft.com/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer), list **app and user** authentication |
| The code implies | STYRIMP requests `https://api.partnercenter.microsoft.com/.default` with the app's secret only (no user). It reads customers, products, subscriptions, Azure entitlements and device batches this way |
| Not confirmed | App-only access for every call. Device changes in particular were not verified. Customer lookups can work while another call is refused |

STYRIMP does not promise that app-only access works for every call. When Partner Center refuses the customer check with 401 or 403, or the app cannot sign in, STYRIMP says that the integration app was rejected.

### Errors in part 2

| What you see | Cause | Solution |
| --- | --- | --- |
| No **App management** page | Wrong role or account type | Sign in with a Global Administrator account of a direct-bill CSP or indirect provider tenant |
| "Partner Center rejected the integration app" when you add a customer (customer check only) | The secret is wrong or expired, the app is not registered in App management, or Partner Center refuses app-only access for this call | Check the three installer values against step 4. Create a new key in **App management** if needed. [Replace the secret](INSTALL.md#admin-client-secret-replacement) in **Settings > Client secrets** |
| "Partner Center has no customer with this tenant ID" | The ID is not a customer of your account, or has no reseller relationship | Check the ID against [Find a customer's tenant ID](GETTING-STARTED.md#find-a-customers-tenant-id) |
| "Partner Center could not confirm this tenant right now" | Partner Center was busy or not reachable | Try again after a few minutes |

## Part 3: Customer portal app (optional)

With this app a person signs in with the account of their own organization. That alone opens nothing. STYRIMP records a request, and a partner administrator approves it and chooses the role. Roles and consent of the first two apps stay as they are.

You need a third registration in your partner directory with its own client ID. Do not change the sign-in app from part 1 to multitenant.

1. **Register the app.** Choose **New registration**.
   - **Name:** the name your customers will recognize, for example `Contoso customer portal`. Their administrator sees it in the consent request.
   - **Supported account types:** **Multiple Entra ID tenants** (older portals: **Accounts in any organizational directory**), without personal Microsoft accounts. Microsoft documents that apps with personal accounts cannot use optional claims, which step 4 needs.
   - Leave **Redirect URI** empty and choose **Register**. Copy the **Application (client) ID**.

2. **Expose the scope.** Repeat steps 2 and 3 of part 1 for this app: the URI `api://<client ID>` and the scope `access_as_user`. Set **Who can consent** to **Admins only**.

3. **Request version 2 tokens.** Open **Manifest** and set `requestedAccessTokenVersion` to `2` (`accessTokenAcceptedVersion` in the older format). Save. STYRIMP refuses version 1 tokens of this app.

   If Microsoft offers the OAuth 2.1 profile for new apps, you do not need it. STYRIMP uses the v2.0 addresses. Microsoft documents that both issue the same access tokens. Source: [Protocol versions](https://learn.microsoft.com/entra/identity-platform/oauth-oidc-protocol-versions).

4. **Add the optional claims.** In the **Manifest**, add these entries to `optionalClaims.accessToken` and keep entries that are already there. In a new app `optionalClaims` can be `null`. Replace that value. Then choose **Save**:

   ```json
   "optionalClaims": {
       "accessToken": [
           { "name": "acct", "essential": false },
           { "name": "amr", "essential": false },
           { "name": "email", "essential": false }
       ]
   }
   ```

   | Claim | Why |
   | --- | --- |
   | `acct` | Tells members (0) from guests (1) of the customer's directory. Guests are refused |
   | `amr` | Contains `mfa` after multifactor authentication. Without it STYRIMP asks the person to sign in again with it |
   | `email` | Shown in the access request and used for request updates if valid. It never identifies anyone |

   `acct` and `amr` are required. When one is missing, nobody gets in. Do not add `idtyp`: STYRIMP then refuses every person. Source: [Optional claims](https://learn.microsoft.com/entra/identity-platform/optional-claims).

5. **Add the redirect address.** Under **Authentication**, add a **Web** redirect URI for the console and each configured external and customer host. Copy the exact addresses from **Settings > Customer sign-in > Set up customer app**:

   `https://<name>/api/customer-auth/callback/customer`

6. **Add the permission.** Under **API permissions > My APIs**, choose this app and its delegated permission `access_as_user`, as in step 7 of part 1. Then grant consent for your own directory.

7. **Create the secret** as in step 9 of part 1. Copy the **Value** and note the expiry date. STYRIMP warns from 30 days before the expiry you save in Settings.

8. **Save the app in STYRIMP.** As a partner administrator open **Settings > Customer sign-in > Set up customer app**. Enter the application (client) ID, the secret **Value** and its expiry date. The app ID must differ from the staff and Partner Center IDs. Choose **Check and save**. STYRIMP checks the pair in your partner tenant and uses it immediately.
   Alternatively, set `CUSTOMER_PORTAL_CLIENT_ID` and `CUSTOMER_PORTAL_CLIENT_SECRET` [on the server](INSTALL.md#optional-customer-organisation-sign-in). The saved app takes precedence.

   You should see **Sign in with your organisation** on the sign-in page. **Settings > Customer sign-in** shows **Customer app configured** with the client ID.

9. **Turn on sign-in before requesting consent.** Open **Settings > Customer sign-in**, select the customer and turn on sign-in. For a new customer, this alone gives nobody access. People need approval and a role. When you turn sign-in back on, previously approved people regain access. If the tenant allows user consent, members may send requests before their administrator grants consent. Then copy the consent link and send it to the customer's administrator. Check the tenant ID and client ID against this format:

   `https://login.microsoftonline.com/<customer tenant ID>/adminconsent?client_id=<client ID>`

   They sign in, check the name and the permission and accept. Then the sign-in page of the portal opens. Until consent is granted, people who cannot consent for themselves see **Administrator approval needed**. Source: [Grant tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent#construct-the-url-for-granting-tenant-wide-admin-consent).

   Microsoft shows an app without a verified publisher as unverified. Tell the administrator to compare the client ID.

10. **Approve the first person in STYRIMP.** After consent, ask one person to sign in with their own organisation account. Then open **Access requests**, check the person and the organization, choose a role and approve.

### Errors in part 3

| What you see | Cause | Solution |
| --- | --- | --- |
| No **Sign in with your organisation** button | No app is saved, the saved app cannot be read, or the values on the server are incomplete or use the client ID of another app | Open **Settings > Customer sign-in**. It says what is missing. Recreate the containers only after a change on the server |
| Microsoft shows `AADSTS50011` | The redirect address of this name is missing | Do step 5 for this name |
| **Administrator approval needed** | The customer's administrator has not given consent | Do step 9 |
| **Multifactor authentication needed**, also after a second sign-in | The customer does not ask for multifactor authentication, or `amr` is missing | Check step 4. The customer sets up multifactor authentication in their own directory |
| **Access refused** | The token does not show a member of a customer's directory, sign-in is off for this customer, the person was refused, or access is paused after a restore. The page does not say which | Check step 4, then **Settings > Customer sign-in** and **Access requests**. Your own staff use **Partner staff** |

### With Entra application proxy

The console works through one application proxy app as before. If customers without a guest account are to reach the portal through application proxy, Microsoft must not ask for a sign-in to your directory first. Use two proxy apps with the same host name:

| App | Internal and external path | Pre-authentication |
| --- | --- | --- |
| Customer portal | `/` | Passthrough |
| Administration | `/msp/` | Microsoft Entra ID |

With one host name, the proxy prompt covers pages under `/msp`, including
`/msp/login`. Give staff that address. The addresses Microsoft returns to after sign-in and all of
`/api` remain reachable through the passthrough app at `/`. STYRIMP checks
sign-in and roles for access to data and actions there.

For a prompt in front of the whole administration, use a
[separate customer host name](INSTALL.md#optional-customer-host-name). Publish
the entire console host with pre-authentication and the customer host with
passthrough. The console host still serves both portals. In one browser only
one account is signed in per host name. Signing in with another account on
that name replaces the previous session.

- The other way round does not work: the pages under `/msp` need files under `/_next`, which belong to `/`.
- Microsoft documents that application proxy uses the app with the most specific path, in its page about [header-based sign-on](https://learn.microsoft.com/entra/identity/app-proxy/application-proxy-configure-single-sign-on-with-headers). This combination was not tried. Test it before you invite customers.
- Set **Translate URLs in headers** to **No** in both apps.

Application proxy is optional. A normal HTTPS address needs none of this.

## What only a live tenant can confirm

- That a registration created as above receives and accepts an access token (step 4 of part 1).
- The exact wording and error codes Microsoft shows.
- That guest users arrive with the claims STYRIMP reads. See [Customer staff](GETTING-STARTED.md#8-let-customer-staff-in).
- That the Partner Center app can make every call app-only.
- That tokens of the customer portal app carry `acct` and `amr` for real customers, and how the consent request looks to their administrators.
- That two application proxy apps can share one host name with different pre-authentication.
- The exact labels in Partner Center and Entra, which Microsoft changes from time to time.
