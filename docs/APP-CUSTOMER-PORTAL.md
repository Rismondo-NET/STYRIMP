# Set up STYRIMP - Customer Portal

With this app, people of a customer sign in with the account of their own organisation. This app is required for customer access. You can add it after installation. [Retire guest accounts](GUEST-ISOLATION.md) explains how to move existing customers. Back to the [overview of all three apps](APP-REGISTRATION.md).

**Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant.

## What this app does

- Signs in members of a customer's own directory, with multifactor authentication.
- Opens nothing by itself. STYRIMP records an access request, and a partner administrator approves it and chooses the role. Roles in the token are ignored.
- Refuses guests of the customer's directory, personal Microsoft accounts and people of your own partner directory. Your staff use `/msp` on the console host.

When it fails, only organisation sign-in stops. Staff continue, so you fix it in the console.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/customer-portal-consent-dark.svg">
  <img alt="Two directories. In your partner directory: 1 the app registration, 2 customer sign-in turned on in STYRIMP. A partner administrator copies the consent link from STYRIMP and sends it to the customer administrator. In the customer's directory: 3 the administrator accepts, which creates an enterprise app with the same client ID, 4 a member signs in with multifactor authentication. Back in your directory: 5 a partner administrator approves the access request and chooses a role" src="images/customer-portal-consent-light.svg">
</picture>

## Who does it

| Task | Who |
| --- | --- |
| Register and configure the app | At least Application Developer in your partner directory. Granting consent there needs at least Cloud Application Administrator |
| Save the app in STYRIMP, turn on sign-in, approve people | A partner administrator with the exact role `Partner.Admin` |
| Consent in a customer's directory | An administrator of that customer with at least Cloud Application Administrator, Application Administrator or Privileged Role Administrator. The app asks only for delegated permissions, which these roles may grant ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)) |

## Before you start

For a first installation, run `sudo ./deploy/install.sh --prepare` in the [unpacked release](INSTALL.md#install). Keep the Web addresses printed under **STYRIMP - Customer Portal**.

On an existing installation, open **Settings > App registrations** and choose **Show setup** on this app’s card for the values to copy. Use [Check manifest](APP-REGISTRATION.md#check-a-manifest) to compare a download from Entra before testing access. The result has up to three groups for this app: **Blocks sign-in** (including the claims `acct` and `amr`, no `idtyp` in user tokens and token version 2), **Review before customers consent** (permissions STYRIMP does not use, which every customer would grant) and **Recommended**. There is no staff check, because `acct` belongs under **Blocks sign-in** here. Only the first group means that sign-in fails.

| You need | Why |
| --- | --- |
| STYRIMP - MSP and STYRIMP - Partner Center | You can register this app before the installation. Enter it in the setup summary or, once STYRIMP runs, in **Settings > Customer sign-in** |
| The host names of the console, and of the external and customer hosts if you use them | Each needs its own redirect address |
| A test customer whose administrator can grant consent | To try the whole path once before you invite others |

## Register the app

Register it in your **partner directory**, next to the other two. Do not turn STYRIMP - MSP into a multitenant app.

Open the [Microsoft Entra admin center](https://entra.microsoft.com/) and go to **Entra ID > App registrations**.

1. **Register.** Choose **New registration**.

   | Field | Value |
   | --- | --- |
   | Name | `STYRIMP - Customer Portal`, or a name your customers recognise. Their administrator sees it in the consent request |
   | Supported account types | **Multiple Entra ID tenants** (older portals: **Accounts in any organizational directory**). Not the option with personal Microsoft accounts: STYRIMP refuses them anyway |
   | Redirect URI | Leave empty. You add it in step 5 |

   Choose **Register**. Copy **Application (client) ID**.

2. **Expose the scope.** Open **Expose an API**. Next to **Application ID URI** choose **Add**, accept `api://<client ID>` and choose **Save**. Then choose **Add a scope**:

   | Field | Value |
   | --- | --- |
   | Scope name | `access_as_user` |
   | Who can consent | Admins only |
   | Admin consent display name | `Use the customer portal` |
   | Admin consent description | `Sign in to the customer portal and call its API as the signed-in user` |
   | State | Enabled |

   Choose **Add scope**. You see `api://<client ID>/access_as_user`. STYRIMP asks for exactly this scope.

   Admins only means that members of a customer can never consent to this app themselves, whatever their directory allows. Only an administrator of the customer can, with the consent link.

3. **Request version 2 tokens.** Open **Manifest**. Inside `api`, set `requestedAccessTokenVersion` to `2` (`accessTokenAcceptedVersion` in the older format). Choose **Save**.

   STYRIMP refuses tokens of this app that are not version 2.0. If Entra offers the OAuth 2.1 profile for new apps, you do not need it: STYRIMP uses the v2.0 endpoints, and Microsoft documents that both issue the same access tokens ([Protocol versions](https://learn.microsoft.com/entra/identity-platform/oauth-oidc-protocol-versions)).

4. **Add the optional claims.** In the **Manifest**, set `optionalClaims.accessToken` as in [Manifest values](#manifest-values). Keep other entries that are already there. In a new app `optionalClaims` can be `null`: replace it. Choose **Save**.

   | Claim | STYRIMP uses it to | When it is missing |
   | --- | --- | --- |
   | `acct` | Tell members (`0`) from guests (`1`) of the customer's directory | Nobody gets in. Guests are refused |
   | `amr` | See `mfa` after multifactor authentication | Nobody gets in. STYRIMP asks to sign in again with multifactor authentication |
   | `email` | Show an address in the access request and send updates | Nothing breaks. It never identifies anyone |

   Do not add `idtyp`. Microsoft sends it in user tokens only on request, and STYRIMP refuses every token that carries it. Microsoft documents `acct`, `email` and `idtyp` as optional claims, and `amr` as an optional claim for v2.0 tokens ([Optional claims reference](https://learn.microsoft.com/entra/identity-platform/optional-claims-reference)).

5. **Add the redirect addresses.** Open **Authentication**. On the **Redirect URI configuration** tab choose **Add Redirect URI**, then **Web**. Add every address from [Redirect addresses](#redirect-addresses). Leave the implicit grant boxes unchecked and **Allow public client flows** set to **No**.

6. **Set the permissions.** Open **API permissions**.
   1. Next to `User.Read` choose **…** and **Remove permission**. STYRIMP does not use it.
   2. **Add a permission > Microsoft Graph > Delegated permissions**. Under **OpenId permissions** select `email`, `offline_access`, `openid` and `profile`. Choose **Add permissions**.
   3. **Add a permission > My APIs**. Choose this app, **Delegated permissions**, `access_as_user`. Choose **Add permissions**. If the app is not listed: Microsoft lists an API there only when it has an owner ([Assign application owner](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis#assign-application-owner)). Add yourself under **Owners**, check in **Expose an API** that `access_as_user` is Enabled, and compare the client ID under **APIs my organization uses**.
   4. Choose **Grant admin consent for \<directory name>** and confirm with **Yes**.

   You see five delegated permissions, each "Granted for \<directory name>". See [Permissions](#permissions) for why.

7. **Create the secret.** Open **Certificates & secrets > Client secrets > New client secret**. Enter a description such as `STYRIMP 2027-06` and an expiry. Microsoft limits a secret to 24 months and recommends less than 12 ([Add credentials](https://learn.microsoft.com/entra/identity-platform/how-to-add-credentials#add-a-credential-to-your-application)). Choose **Add**. Copy the **Value**. Note the description, the **Secret ID** and the date in **Expires**: they identify this row when you delete it later.

## Manifest values

Compare your **Manifest** (Microsoft Graph format) with these values after the steps above. Replace `<client ID>`, `<scope ID>` and the host names. `<scope ID>` is the `id` Entra gave the scope in step 2: read it under `api.oauth2PermissionScopes`. Do not paste this over the whole manifest. Edit only these properties and keep everything else.

```json
{
  "signInAudience": "AzureADMultipleOrgs",
  "identifierUris": ["api://<client ID>"],
  "api": {
    "requestedAccessTokenVersion": 2,
    "oauth2PermissionScopes": [
      {
        "id": "<scope ID>",
        "value": "access_as_user",
        "type": "Admin",
        "isEnabled": true,
        "adminConsentDisplayName": "Use the customer portal",
        "adminConsentDescription": "Sign in to the customer portal and call its API as the signed-in user"
      }
    ]
  },
  "optionalClaims": {
    "accessToken": [
      { "name": "acct", "essential": false },
      { "name": "amr", "essential": false },
      { "name": "email", "essential": false }
    ]
  },
  "requiredResourceAccess": [
    {
      "resourceAppId": "00000003-0000-0000-c000-000000000000",
      "resourceAccess": [
        { "id": "37f7f235-527c-4136-accd-4a02d197296e", "type": "Scope" },
        { "id": "14dad69e-099b-42c9-810b-d002981feec1", "type": "Scope" },
        { "id": "64a6cdd6-aab1-4aaf-94b8-3cc8405e90d0", "type": "Scope" },
        { "id": "7427e0e9-2fba-42fe-b0c0-848c9e6a8182", "type": "Scope" }
      ]
    },
    {
      "resourceAppId": "<client ID>",
      "resourceAccess": [
        { "id": "<scope ID>", "type": "Scope" }
      ]
    }
  ],
  "web": {
    "redirectUris": [
      "https://<console host>/api/customer-auth/callback/customer"
    ],
    "implicitGrantSettings": {
      "enableAccessTokenIssuance": false,
      "enableIdTokenIssuance": false
    }
  }
}
```

| Value | Meaning |
| --- | --- |
| `AzureADMultipleOrgs` | Work or school accounts of any directory ([manifest reference](https://learn.microsoft.com/entra/identity-platform/reference-microsoft-graph-app-manifest)) |
| `requestedAccessTokenVersion: 2` | v2.0 access tokens |
| `"type": "Admin"` | Who can consent: Admins only |
| `00000003-0000-0000-c000-000000000000` | Microsoft Graph |
| `37f7…296e`, `14da…feec1`, `64a6…90d0`, `7427…8182` | `openid`, `profile`, `email`, `offline_access`, as listed in the [Microsoft Graph permissions reference](https://learn.microsoft.com/graph/permissions-reference) |
| The second `requiredResourceAccess` entry | The app's permission on its own scope |
| `redirectUris` | One line per host. See [Redirect addresses](#redirect-addresses) |

## Permissions

| API | Permission | Type | Who consents | Why |
| --- | --- | --- | --- | --- |
| STYRIMP - Customer Portal (this app) | `access_as_user` | Delegated | You in your directory, then an administrator in each customer directory | The token STYRIMP's API accepts for customers |
| Microsoft Graph | `openid` | Delegated | The same consents | Sign-in |
| Microsoft Graph | `profile` | Delegated | The same consents | Name of the person in the access request |
| Microsoft Graph | `email` | Delegated | The same consents | Address of the person, if Microsoft has one |
| Microsoft Graph | `offline_access` | Delegated | The same consents | Session renewal after approval |
| Microsoft Graph | `User.Read` | Removed | | Not used |

Why the list looks like this:

- **Microsoft documents** that `openid`, `profile`, `email` and `offline_access` are OpenID Connect scopes hosted on Microsoft Graph, and that a v2.0 sign-in needs no `User.Read` to get an ID token ([Microsoft Graph permissions reference](https://learn.microsoft.com/graph/permissions-reference)). It also documents that granting tenant-wide admin consent can revoke permissions granted tenant-wide before ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)).
- **The code implies:** STYRIMP requests exactly `openid profile email offline_access api://<client ID>/access_as_user`, reads the person from the ID token and calls no Microsoft Graph endpoint with the customer's token. Listing all five lets one admin consent cover the whole request. Whether a customer without them would see a second prompt was not checked.
- **The code implies:** STYRIMP never signs in people of your own directory with this app. The consent in your directory is not needed for sign-in. It shows that the list is complete before a customer sees it.
- **Check secret** requests an app token for Microsoft Graph in your directory with the secret and reads no data. It confirms that Microsoft accepts the secret, not that sign-in or consent work.

## Redirect addresses

Register each address as **Web**. Before installation, copy every address under **STYRIMP - Customer Portal** from the `--prepare` sheet. If the name or port changes, repeat `--prepare` to print the corrected addresses. On an existing installation, copy the current list from **Settings > App registrations**. Include any external and customer addresses shown.

Keep the redirect addresses of STYRIMP - MSP as they are.

## Enter it in STYRIMP

1. As a partner administrator open **Settings > App registrations**. On the **STYRIMP - Customer Portal** card choose the link **Set up customer app**. It opens **Settings > Customer sign-in**.
2. There choose **Set up customer app** again. The dialog opens at **1 of 2 · Register the app in Microsoft Entra**: a short version of this guide with the redirect addresses of this installation. Compare them with what you entered in Entra.
3. Choose **Enter app details**.
4. Fill in **Client (application) ID**, **Secret value** (the secret **Value**, never the Secret ID) and **Expiry date** (DD.MM.YYYY). The client ID must differ from STYRIMP - MSP and STYRIMP - Partner Center.
5. Choose **Check and save**. STYRIMP checks the pair with Microsoft in your partner directory and uses it at once. No restart.

Later, **Manage app** on **Settings > Customer sign-in** opens the same dialog for the saved app. **Replace secret**, **Correct expiry date** and **Replace app** are on the card under **Settings > App registrations**.

You see **Sign in with your organisation** on the sign-in page, and the card under **Settings > App registrations** shows **Configured** Yes with the client ID.

Alternatively, set `CUSTOMER_PORTAL_CLIENT_ID` and `CUSTOMER_PORTAL_CLIENT_SECRET` on the server: [Set up customer organisation sign-in](INSTALL.md#set-up-customer-organisation-sign-in). A pair saved in the console takes precedence over the server values.

## Consent in each customer directory

1. **Turn on sign-in first.** In **Settings > Customer sign-in**, open the customer and turn on sign-in. For a new customer this alone gives nobody access. When you turn it back on later, people approved before regain access.
2. **Send the consent link** to the customer's administrator. STYRIMP shows it with the customer. Check it against this form:

   `https://login.microsoftonline.com/<customer tenant ID>/adminconsent?client_id=<client ID>`

   Microsoft documents this address for [tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent#construct-the-url-for-granting-tenant-wide-admin-consent).
3. **The administrator accepts.** They sign in, compare the app name and the client ID, check the permissions and accept. Microsoft marks an app without a verified publisher as unverified, so the client ID is what they compare. Afterwards the app appears in their **Enterprise apps** with your client ID.
4. **Approve the first person.** Ask one member to sign in with their own account. They see that their request is waiting. Then open **Access requests**, check the person and the organisation, choose a role and approve. The person then chooses **Check again**, or signs in again.

Until an administrator of the customer has consented, every member sees **Administrator approval needed** and cannot send a request. The scope is **Admins only**, so a member cannot consent, even where the customer's directory allows user consent. After consent, approval in STYRIMP is still required.

## Check that it works

1. After approval, the first person chooses **Check again** or signs in again and sees the portal.
2. Reload **Settings > App registrations**. On **STYRIMP - Customer Portal**, **Last customer sign-in** shows the time of that sign-in.
3. **Check secret** shows **Secret accepted by Microsoft** with the time. It requests an app token for Microsoft Graph, reads no data and changes nothing. It does not show that sign-in or consent work.

## Usual errors

| What you see | Cause | Fix |
| --- | --- | --- |
| No **Sign in with your organisation** button | No app is saved, the saved app cannot be read, or the server values are incomplete or reuse another app's client ID | **Settings > App registrations** says which. Fix it there or on the server |
| Microsoft shows `AADSTS50011` | The redirect address of this host is missing | Add it from [Redirect addresses](#redirect-addresses) |
| **Administrator approval needed** | No consent in the customer's directory yet | Send the consent link. See [Consent in each customer directory](#consent-in-each-customer-directory) |
| **Pending approval** | The request is saved and waits for a partner administrator. STYRIMP does not email the person about the decision | Approve it under **Access requests**, assign a role, then tell the person to choose **Check again** |
| **Multifactor authentication needed**, also after a second sign-in | The customer does not require multifactor authentication, or `amr` is missing | Check step 4. The customer sets up multifactor authentication in their own directory |
| **Access refused** | Not a member of the customer's directory, `acct` missing, `idtyp` present, sign-in off for this customer, the person refused, or access paused after a restore. The page does not say which | Check steps 3 and 4, then **Settings > Customer sign-in** and **Access requests** |
| Your own staff are refused | People of your partner directory never use this app | They open `/msp` on the console host |
| STYRIMP says "Microsoft says this is not a valid secret for application …" | The Secret ID was copied, or the secret is from another app | Copy the **Value** of a secret of this app |
| STYRIMP says "This client secret has expired in Entra" | The secret ran out | Create a new one and replace it |

## Rotate the secret without downtime

Do this before the expiry date. STYRIMP reminds partner administrators from 30 days before it.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps: create a second secret, replace it in STYRIMP, check a new sign-in or sync after the replacement, delete the old secret" src="images/secret-rotation-light.svg">
</picture>

1. **Create a second secret** in Entra as in step 7, and note its description, Secret ID and expiry. The old one stays valid.
2. **Replace it in STYRIMP.** **Settings > App registrations > STYRIMP - Customer Portal > Replace secret.** Paste the Value and enter the expiry date. STYRIMP checks it with Microsoft first. The client ID stays the same. Customers keep their sessions and need no new consent.
3. **See that access works.** Wait for a customer sign-in, or ask one person to sign in. Then reload **Settings > App registrations**. Wait until **Last customer sign-in** shows a time. A change of client ID also requires a fresh sign-in.
4. **Delete the old secret** in Entra, only after step 3 worked: the row whose description and Secret ID you noted for the old secret. If you cannot identify it for certain, leave it to expire.

For the original registration, **Use installation values** checks the server pair before restoring it. Without a server pair, **Remove app** turns organisation sign-in off. Approvals and roles stay.

## Replace the app

Register the new app with its own scope, claims, redirect addresses and secret. Follow [Replace an app](APP-REGISTRATION.md#replace-an-app). **Check app** requests a Graph token in the partner directory. Open **Check manifest for the new app** in the review dialog to compare the new client ID and redirect addresses locally.

Review the number of customers with sign-in on and the number of approved people. After switching, old app tokens are refused. Everyone using organisation sign-in must sign in again. Staff continue. Every customer administrator must consent to the new app. Send the updated [consent link](#consent-in-each-customer-directory) to each one. Consent remains **Not verified** even after a sign-in. Existing approvals and roles stay with the same person in the same directory.

Verify a fresh sign-in before finishing the change. Going back also requires a fresh sign-in. Check consent for the restored app.

## Recover over SSH

Use this only when the console itself is unreachable. Staff sign-in does not depend on this app. Set `ROOT` to the folder of your installation. The command passes it as `STYRIMP_INSTALL_ROOT`, otherwise the script picks the standard folder.

```bash
ROOT=/opt/styrimp   # the installation path, see "Start here" in INSTALL.md
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" replace CUSTOMER_PORTAL_CLIENT_SECRET \
  --client-id '<client ID>' --expires-at 2027-06-30T00:00:00Z --reason "Restore customer sign-in"
```

The script asks for the Value twice without showing it, checks it with Microsoft and writes an audit event. Supply the active client ID. Use `review` then `back CUSTOMER_PORTAL_CLIENT_SECRET` with the reported `--revision` to check and restore the previous app. Use the expiry date at 00:00 UTC.

`clear-app CUSTOMER_PORTAL_CLIENT_SECRET --reason "…"` removes only the replacement and restores the original app. `clear CUSTOMER_PORTAL_CLIENT_SECRET --reason "…"` removes the saved app only when no replacement exists. Then the server pair applies, or organisation sign-in is off. For an unreadable replacement file see `clear apps` in the recovery guide. Note that `clear all`, used for the other store, removes the saved Customer Portal app too: keep its client ID, a valid secret Value and its expiry date at hand. See [What each clear removes](APP-MSP.md#what-each-clear-removes). [Recover over SSH when sign-in is unavailable](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) has the full reference.

## With Entra application proxy

The console works through one application proxy app as before. If customers reach the portal through application proxy, Microsoft must not ask them to sign in to your directory first. Use two proxy apps with the same host name:

| App | Internal and external path | Pre-authentication |
| --- | --- | --- |
| Customer portal | `/` | Passthrough |
| Administration | `/msp/` | Microsoft Entra ID |

With one host name, the proxy prompt covers pages under `/msp`, including `/msp/login`. Give staff that address. The addresses Microsoft returns to after sign-in and all of `/api` stay reachable through the passthrough app at `/`. STYRIMP checks sign-in and roles for data and actions there.

For a prompt in front of the whole administration, use a [separate customer host name](INSTALL.md#optional-customer-host-name). Publish the console host with pre-authentication and the customer host with passthrough. In one browser only one account is signed in per host name.

- The other way round does not work: the pages under `/msp` need files under `/_next`, which belong to `/`.
- Microsoft documents that application proxy uses the app with the most specific path, in its page about [header-based sign-on](https://learn.microsoft.com/entra/identity/app-proxy/application-proxy-configure-single-sign-on-with-headers). This combination was not tried. Test it before you invite customers.
- Set **Translate URLs in headers** to **No** in both apps.

## What only a live tenant can confirm

- That tokens of this app carry `acct` and `amr` for real customers.
- That removing `User.Read` and listing the four OpenID Connect permissions lets one admin consent cover the whole sign-in.
- How the consent request looks to a customer's administrator.
- That two application proxy apps can share one host name with different pre-authentication.
- Microsoft's exact menu names, messages and error codes.
