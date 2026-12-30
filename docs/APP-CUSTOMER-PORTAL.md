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
| Register and configure the app | At least Application Developer in your partner directory |
| Save the app in STYRIMP, turn on sign-in, approve people | A partner administrator with the exact role `Partner.Admin` |
| Consent in a customer's directory | An administrator of that customer with at least Cloud Application Administrator, Application Administrator or Privileged Role Administrator. The app asks only for delegated permissions, which these roles may grant ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)) |

## Before you start

**New apps only:** just registered, without a secret, consent or other settings. Pasting over an existing or shared app would drop its other settings. Use [Check manifest](APP-REGISTRATION.md#check-a-manifest), the [manual steps](#manual-setup) and [staged checks](APP-REGISTRATION.md#clean-up-an-existing-app) with the owner.

## Register the app

1. In your partner directory, open [Entra ID](https://entra.microsoft.com/) **> App registrations > New registration**. Register **STYRIMP - Customer Portal** for **Multiple Entra ID tenants** (work or school accounts only). Leave **Redirect URI** empty. Copy **Application (client) ID** from **Overview**. Keep the staff app single tenant.
2. In **Settings > Customer sign-in > Set up customer app** or **Settings > App registrations > Show setup**, enter the new client ID. Before installation, use `sudo ./deploy/install.sh --prepare` and choose **2 Customer Portal**.
3. In **Manifest**, match the read-only `appId`. Choose **Copy manifest 1**, paste it over the whole text and save. This exposes the scope, adds the [Web addresses](#redirect-addresses) and requests v2 access tokens with `acct`, `amr` and `email`.
4. Do the same with **Copy manifest 2** in the same app. Review the [five delegated permissions](#permissions). If Entra refuses a save, reload the page and use [manual setup](#manual-setup) with the IDs already saved.
5. **Create the secret.** In **Certificates & secrets > Client secrets > New client secret**, enter a description and expiry, then choose **Add**. Copy the **Value** now. Note the description, Secret ID and expiry for [rotation](#rotate-the-secret-without-downtime).
6. [Enter it in STYRIMP](#enter-it-in-styrimp). Each customer administrator [reviews consent](#consent-in-each-customer-directory) separately. Approve access and assign roles in STYRIMP.

## Manual setup

For a new app without the manifests, follow these steps after registration, then create the secret above. On an existing app, add only missing settings after review.

1. In **Expose an API**, save `api://<client ID>` and enable `access_as_user`, **Admins only**. Use **Use the customer portal** and **Sign in to the customer portal and call its API as the signed-in user** for the consent name and description.
2. In **Manifest**, set `api.requestedAccessTokenVersion` to `2`. The [access token format](https://learn.microsoft.com/entra/identity-platform/access-tokens#token-formats) is independent of the sign-in endpoint.
3. Add the [manifest values](#manifest-values) and save.
4. In **Authentication > Add Redirect URI > Web**, add each [redirect address](#redirect-addresses). Leave implicit grants and public client flows off.
5. In **API permissions > Add a permission**, add the four Microsoft Graph delegated **OpenId permissions** below and this app’s delegated `access_as_user` under **My APIs**. If missing, check the [owner](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis#assign-application-owner) and enabled scope. Review any extra entries, including the default `User.Read`, before sharing the consent link.

## Manifest values

If `optionalClaims` is null, use this value. Otherwise merge the missing entries into `optionalClaims.accessToken` and retain the other settings.

```json
{
  "accessToken": [
    { "name": "acct", "essential": false },
    { "name": "amr", "essential": false },
    { "name": "email", "essential": false }
  ]
}
```

STYRIMP needs `acct` equal to `0` (member) and `mfa` in `amr`. Email is optional. Keep `idtyp` out of user tokens. See the [optional claims reference](https://learn.microsoft.com/entra/identity-platform/optional-claims-reference).

## Permissions

| API | Permission | Type | Who consents | Why |
| --- | --- | --- | --- | --- |
| STYRIMP - Customer Portal (this app) | `access_as_user` | Delegated | An administrator in each customer directory | The token STYRIMP's API accepts for customers |
| Microsoft Graph | `openid` | Delegated | The same administrator | Sign-in |
| Microsoft Graph | `profile` | Delegated | The same administrator | Name of the person in the access request |
| Microsoft Graph | `email` | Delegated | The same administrator | Address of the person, if Microsoft has one |
| Microsoft Graph | `offline_access` | Delegated | The same administrator | Session renewal after approval |
| Microsoft Graph | `User.Read` | Delegated | None needed | Unused by STYRIMP |

Why the list looks like this:

- **Microsoft documents** that `openid`, `profile`, `email` and `offline_access` are OpenID Connect scopes hosted on Microsoft Graph, and that a v2.0 sign-in needs no `User.Read` to get an ID token ([Microsoft Graph permissions reference](https://learn.microsoft.com/graph/permissions-reference)). It also documents that granting tenant-wide admin consent can revoke permissions granted tenant-wide before ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)).
- STYRIMP requests the five scopes at sign-in and renewal. `profile` supplies identity claims. Email is optional. [Listing the scopes](APP-REGISTRATION.md#sign-in-requirements) makes admin consent predictable. STYRIMP calls no Microsoft Graph endpoint with the customer’s token and needs no Graph application permission.
- The API checks the customer issuer and tenant, user object ID, this app’s client ID in both `aud` and `azp`, and `access_as_user` in `scp`. Consent in the partner directory is unnecessary for customer sign-in and cannot cover any customer directory.
- **Check secret** requests an app token for Microsoft Graph in your directory with the secret and reads no data. It confirms that Microsoft accepts the secret, not that sign-in or consent work.

## Redirect addresses

Register each exact HTTPS address as **Web**. Before installation, copy every address under **STYRIMP - Customer Portal** from the `--prepare` sheet. If the name or port changes, repeat `--prepare` to print the corrected addresses and edit them under **Authentication > Web**. Do not paste a manifest again. On an existing installation, copy the current list from **Settings > App registrations**. Include any external and customer addresses shown.

Keep the redirect addresses of STYRIMP - MSP as they are.

## Enter it in STYRIMP

1. As a partner administrator open **Settings > App registrations**. On the **STYRIMP - Customer Portal** card choose the link **Set up customer app**. It opens **Settings > Customer sign-in**.
2. There choose **Set up customer app** again. The dialog opens at **1 of 2 · Register the app in Microsoft Entra**: compare the Web addresses under **Manual setup and Web addresses** with Entra.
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
3. **The administrator accepts.** They sign in, compare the app name and the client ID, check every requested permission and accept only if all are approved. Microsoft marks an app without a verified publisher as unverified, so the client ID is what they compare. Afterwards the app appears in their **Enterprise apps** with your client ID.
4. **Approve the first person.** Ask one member to sign in with their own account. They see that their request is waiting. Then open **Access requests**, check the person and the organisation, choose a role and approve. The person then chooses **Check again**, or signs in again.

With **Admins only**, members without consent see **Administrator approval needed** and cannot send a request. This applies even where the customer's directory allows user consent. After consent, approval in STYRIMP is still required.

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
| **Multifactor authentication needed**, also after a second sign-in | The customer does not require multifactor authentication, or `amr` is missing | Check the [manifest values](#manifest-values). The customer sets up multifactor authentication in their own directory |
| **Access refused** | Not a member of the customer's directory, `acct` missing, `idtyp` present, sign-in off for this customer, the person refused, or access paused after a restore. The page does not say which | Check [manual setup](#manual-setup), then **Settings > Customer sign-in** and **Access requests** |
| Your own staff are refused | People of your partner directory never use this app | They open `/msp` on the console host |
| STYRIMP says "Microsoft says this is not a valid secret for application …" | The Secret ID was copied, or the secret is from another app | Copy the **Value** of a secret of this app |
| STYRIMP says "This client secret has expired in Entra" | The secret ran out | Create a new one and replace it |

## Rotate the secret without downtime

Do this before the expiry date. STYRIMP reminds partner administrators from 30 days before it.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps: create a second secret, replace it in STYRIMP, check a new sign-in or sync after the replacement, delete the old secret" src="images/secret-rotation-light.svg">
</picture>

1. **Create a second secret** in Entra as in [step 5](#register-the-app), and note its description, Secret ID and expiry. The old one stays valid.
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
- Whether a member sees another consent prompt after the customer administrator grants the five delegated permissions.
- How the consent request looks to a customer's administrator.
- That two application proxy apps can share one host name with different pre-authentication.
- Microsoft's exact menu names, messages and error codes.
