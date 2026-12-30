# App registrations

STYRIMP uses three app registrations in your partner directory. Two are required before you install. You need the third before customers can sign in. To move existing customers, see [Retire guest accounts](GUEST-ISOLATION.md).

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/app-registrations-overview-dark.svg">
  <img alt="Three rows. STYRIMP - MSP signs in your staff through Entra ID. STYRIMP - Partner Center lets STYRIMP read Partner Center and, optionally, Microsoft Graph billing. STYRIMP - Customer Portal signs in people of a customer with their own organisation. Under each row: what stops when it fails" src="images/app-registrations-overview-light.svg">
</picture>

| App | What it does | Needed | When it fails | Guide |
| --- | --- | --- | --- | --- |
| **STYRIMP - MSP** | Signs in members of your partner staff. Carries their STYRIMP roles | Always | Staff cannot sign in. Customer organisation sign-in continues. Restore app settings in Entra. Recover a failed secret over SSH | [Set up STYRIMP - MSP](APP-MSP.md) |
| **STYRIMP - Partner Center** | Reads customers, licenses, subscriptions, Azure entitlements and devices. With one additional permission it can read Azure usage and Microsoft invoice lines | Always | New customers cannot be checked and syncs stop. Sign-in keeps working | [Set up STYRIMP - Partner Center](APP-PARTNER-CENTER.md) |
| **STYRIMP - Customer Portal** | Lets people of a customer sign in with their own organisation account | Required for customer sign-in | Organisation sign-in stops. Staff continue | [Set up STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md) |

The names are suggestions for Entra. An app that already exists keeps its name, its IDs and its assignments. STYRIMP finds an app by its client ID, never by its name. Older guides and installations call the first two the sign-in app and the Partner Center (integration) app, and the third the customer app.

## Which apps you need

| You want | Apps |
| --- | --- |
| Staff only | STYRIMP - MSP and STYRIMP - Partner Center |
| Customer sign-in through their organisation | All three |
| [Azure usage](AZURE-COSTS.md) or [Microsoft invoice import](PARTNER-INVOICES.md) | STYRIMP - Partner Center with the Microsoft Graph application permission `PartnerBilling.Read.All` |

Each app has its own client ID. Create all three in the same partner directory. STYRIMP compares tenant IDs to recognise your staff, and it refuses a Customer Portal client ID that equals one of the other two.

## Sign-in requirements

Guests cannot sign in. Both sign-in apps need the `acct` access token claim to identify members (`0`). Customer Portal also needs v2 access tokens with `mfa` in `amr` and no `idtyp` in user tokens. Entra calls these [optional claims](https://learn.microsoft.com/entra/identity-platform/optional-claims-reference). STYRIMP checks the values in the token.

- Copy each app’s exact [HTTPS Web redirect](https://learn.microsoft.com/entra/identity-platform/reply-url), including the port and path. Both apps use the authorisation code flow with PKCE.
- Expose and enable each app’s own `api://<client ID>/access_as_user`. **Admins only** is recommended to restrict consent.
- STYRIMP requests that scope and four [OpenID Connect scopes](https://learn.microsoft.com/entra/identity-platform/scopes-oidc) at sign-in and renewal. It uses `openid` for sign-in, `profile` for identity claims, `offline_access` for renewal and `email` for an address when available. Email is optional.
- List all five as delegated permissions for [admin consent in the portal](https://learn.microsoft.com/entra/identity-platform/consent-types-developer). A missing list entry alone does not prove a grant is missing. Listing a scope neither exposes it nor grants consent.

## First installation or later

**First installation**

1. In the [unpacked release](INSTALL.md#install), run `sudo ./deploy/install.sh --prepare`. Enter the console name. Add `--advanced` for custom ports or more host names. Keep the printed sheet. Repeat the command to correct an address.
2. Set up [STYRIMP - MSP](APP-MSP.md). Copy the Web addresses under its name on the sheet. Keep the tenant ID, client ID, secret **Value** and expiry date safe. The Secret ID will not work.
3. Set up [STYRIMP - Partner Center](APP-PARTNER-CENTER.md). Note the client ID, key and expiry date.
4. Run `sudo ./deploy/install.sh` and keep the addresses with Enter. It asks for both apps. Add `--advanced` to record expiry dates now. You may skip a date. STYRIMP then shows "Record the expiry date" until you enter it.

**Adding customer sign-in later.** STYRIMP keeps running while you do this:

1. Set up [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md) in Entra.
2. Save it in STYRIMP. No installer run and no restart are needed.
3. Turn on sign-in for one customer, send the consent link to their administrator, and approve the first person.

## Where to click

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/entra-where-to-click-dark.svg">
  <img alt="Map of the Microsoft Entra admin center: Entra ID, then App registrations with the pages Overview, Authentication, Certificates and secrets, API permissions, Expose an API, App roles, Manifest and Branding and properties, and Enterprise apps with Properties, Users and groups and Permissions. Separately Partner Center, Settings, Account settings, App management. Badges mark which app needs which page" src="images/entra-where-to-click-light.svg">
</picture>

The map uses Microsoft's menu names. Microsoft renames them from time to time. Each guide names the page for every step.

## Secrets and their expiry

Each app signs in to Microsoft with a client secret. Microsoft limits an Entra client secret to 24 months and recommends less than 12 ([Add credentials](https://learn.microsoft.com/entra/identity-platform/how-to-add-credentials#add-a-credential-to-your-application)). When a secret expires, the matching column of the table above stops.

- STYRIMP reminds partner administrators from 30 days before a known expiry date, in the bell and on **Settings > App registrations**.
- A secret from the installation has a known date only if you entered it in the installer or with **Record expiry date**. Without a date STYRIMP shows "Record the expiry date" and nothing else. It does not guess.
- STYRIMP never creates or deletes secrets in Entra. You create the new one, STYRIMP checks and uses it, you delete the old one.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps. 1 Create a new client secret in Entra, or Add key in Partner Center, while the old one stays valid. 2 Replace secret in STYRIMP, which checks it with Microsoft before use. 3 Check a new sign-in or sync after the replacement. 4 Delete the old secret in Entra" src="images/secret-rotation-light.svg">
</picture>

Every guide has the same two sections for this: **Rotate the secret without downtime** and **Recover over SSH**.

## What STYRIMP shows about each app

Open **Settings > App registrations** as a partner administrator with the exact role `Partner.Admin`. Each app has its own card with three kinds of fact:

| Fact | Means | Does not mean |
| --- | --- | --- |
| **Configured** | A tenant ID, a client ID and a secret are present | That Microsoft accepts them |
| **Secret accepted by Microsoft** | STYRIMP itself sent this very secret to Microsoft and got an app token, at the time shown. **Check secret** does this on request: it requests a token for Microsoft Graph, or for Partner Center for that app, reads no data and changes nothing | That sign-in, consent or any permission works. A secret from the installation that STYRIMP never sent shows "Not checked by STYRIMP" |
| **Staff check** | A partner administrator signed in as a member of the partner directory with this MSP app on the date shown | That every administrator can sign in. STYRIMP checks each staff account on every request |
| **Your current sign-in**, **Last license or device sync**, **Last Azure cost sync**, **Last customer sign-in** | STYRIMP saw real work succeed with this app, at the time shown. STYRIMP - MSP shows when your current session signed in, STYRIMP - Partner Center the last sync of each kind, STYRIMP - Customer Portal the last customer sign-in | That an earlier sign-in or sync proves the new secret works |

After a change, wait until a time appears. “Not seen since the change on DD.MM.YYYY” means the last recorded use was earlier. “Not seen yet” means there is no recorded use. Older staff sessions can show “Before this version was installed”.

The card also shows the client ID with **Open in Entra**, where the secret comes from (Installation, or Replaced in STYRIMP on a date), the expiry date and the next action. For STYRIMP - MSP and STYRIMP - Customer Portal it shows the exact redirect addresses of this installation.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/app-registrations-dark.png">
  <img alt="Settings, App registrations with fictional data. Each app has a card. The card of STYRIMP - MSP shows tenant ID, client ID, redirect address, secret source, expiry date and the actions" src="images/app-registrations-light.png">
</picture>

## Replace an app

Use **Replace secret** for a new secret on the same app. To change the client ID of **STYRIMP - Partner Center** or **STYRIMP - Customer Portal**, use the following steps. For **STYRIMP - MSP**, follow [Replace the staff app](APP-MSP.md#replace-the-staff-app). A trial sign-in is required before switching or going back.

1. Register the new app in the same partner directory. Keep both apps and their secrets working. Each app must have a distinct client ID, including any prepared or previous app.
2. On the existing card choose **Replace app**. Enter the new client ID, secret **Value** and expiry (DD.MM.YYYY). Choose **Check app**. STYRIMP saves a successful preparation encrypted. The current app stays in use.
3. Review the impact. You can close the dialog and choose **Review replacement** and **Review impact** later. **Discard preparation** cancels the change. For Customer Portal, check the new manifest here. The ordinary card still checks the current app.
4. Choose **Switch app**. STYRIMP repeats the checks and activates both fields together. Verify [Partner Center reads](APP-PARTNER-CENTER.md#replace-the-app) or [customer sign-in](APP-CUSTOMER-PORTAL.md#replace-the-app). Earlier activity does not prove access with this pair.
5. Under **Manage replacement**, choose **Review impact** and **Restore previous app** to go back. STYRIMP first checks the exact pair saved at the switch. If that check fails, the current app stays in use. See [SSH recovery](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable).
6. Once access works, choose **Manage replacement > Finish replacement** and confirm. This removes the saved way back for this change. STYRIMP never removes a registration or secret from Entra.

**Check secret**, **Replace secret** and expiry corrections always apply to the app currently in use. A prepared pair stays separate. Installation credentials are unavailable while a replacement is prepared or in use. The original installation and credential files remain intact for older releases. Keep the original credentials valid if you may roll back the software.

## Clean up an existing app

1. **Identify the app.** Match the active client ID to **App registrations** and the service principal under **Enterprise apps** in each directory. For Partner Center, also check **App management**. Ask both sets of owners about other clients, installations and scheduled jobs. Review sign-in logs.
2. **Prepare recovery.** Keep an Entra admin center session open. Verify a second administrator can sign in and manage the app. Record settings, resource IDs, permission types, assignments and redirects without secret values or tokens. Under **Enterprise apps > the app > Permissions**, record **Admin consent** and individual **User consent** grants. Read the grant IDs with Microsoft Graph or PowerShell. For Customer Portal, repeat in each customer directory with its administrator.
3. **Add missing settings first.** [Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/restore-permissions) applies the entire configured list and removes unlisted tenant-wide grants. Before using the button, list every recorded tenant-wide permission you need to keep and review the full request. If any cannot be listed or the request includes unapproved access, stop and [grant just the missing approved permission with Microsoft Graph](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent). If a delegated grant for that API exists, [update it](https://learn.microsoft.com/graph/api/oauth2permissiongrant-update?view=graph-rest-1.0) with existing and new scopes together. Verify both admin and individual grants in each affected directory.
4. **Test with fresh tokens.** Test a new administrator sign-in in a private window. Check staff roles, customer access and renewal as applicable. For Partner Center and Graph billing, restart the API or wait for old tokens to expire before testing reads and enabled imports. Allow 90 minutes with [Microsoft’s default 60–90 minute lifetime](https://learn.microsoft.com/entra/identity-platform/access-tokens#token-lifetime), longer for extended lifetimes. STYRIMP stops reusing tokens five minutes before expiry. Check shared workloads with their owners.
5. **Remove one confirmed surplus item at a time.** [Removing an entry does not revoke a grant](https://learn.microsoft.com/entra/identity-platform/howto-update-permissions). Recheck **Enterprise apps > Permissions** and revoke only confirmed surplus access. For [individual grants](https://learn.microsoft.com/entra/identity/enterprise-apps/manage-application-permissions), use Microsoft Graph or PowerShell, since the portal cannot revoke them. Target only the confirmed grant ID. [Keep required scopes](https://learn.microsoft.com/graph/api/oauth2permissiongrant-update?view=graph-rest-1.0) on that grant. Avoid the sample scripts that remove all grants. Repeat step 4 after each change.
6. **If a test fails, stop.** Restore the setting in the open Entra session, even if staff cannot access STYRIMP. For a permission, add the entry back first, then [restore consent](https://learn.microsoft.com/entra/identity/enterprise-apps/restore-permissions) as in step 3 and retest. Use [SSH recovery](APP-MSP.md#recover-over-ssh) only for a secret problem.

## Check a manifest

In **Settings > App registrations**, choose **Show setup** on an app to copy the values for this installation. Copy the HTTPS Web addresses for each app, including the console port. Only Customer Portal uses the customer-only host. Check missing host names in **Settings > General**. For Partner Center, keep the web app created by **App management** and its account type.

1. Open **Entra ID > App registrations**, select the app by client ID and choose **Manifest**. Download the Microsoft Graph JSON. For an older Azure AD Graph file, download a fresh copy.
2. On the matching STYRIMP card choose **Check manifest**. Paste the JSON or choose the file (up to 1 MiB). The browser checks it immediately without sending or storing it. Credential fields do not appear in results. Close the dialog to clear the comparison.
3. Read the headline, for example "Nothing in this manifest blocks sign-in · 4 recommendations", then the groups in this order. The check lists only the groups that apply:
   - **Blocks sign-in** (**Blocks access** for Partner Center). Settings that make sign-in fail: a wrong app ID or account type (personal accounts together with work or school accounts do not support the `acct` claim), a missing or inexact callback address, `access_as_user` missing, disabled or duplicated, a wrong Application ID URI, a wrong token version where STYRIMP requires one, claims the customer app is refused without, a missing `Partner.Admin` role, staff roles that cannot be assigned to people (if neither role can be, nobody can sign in), or an MSP groups claim that emits roles. Fix these first. This is the only group in red.
   - **Staff check**, MSP only. The `acct` claim on the access token, missing or listed twice. In this version STYRIMP refuses staff sign-in without it. The result shows the Entra steps. Sign out and sign in again afterwards. The customer app needs `acct` too: there it is under **Blocks sign-in**.
   - **Review before customers consent**, customer app only. Check extra permissions with the owner before sharing the link. Customer administrators see the configured request in their own directory.
   - **Recommended**. Review additional addresses, implicit grant, public client flows, consent settings, missing delegated entries, unused permissions and retired roles. A disabled `Partner.Admin` role may still have assignments. For Partner Center, sign-in settings and an exposed API may come from **App management**. A wrong `PartnerBilling.Read.All` type affects only Azure usage and invoice import. Follow [Clean up an existing app](#clean-up-an-existing-app) before changing settings.
   - **Incomplete check** or **… not checked**. Without the console's callback addresses, or without a saved client ID, the check cannot compare everything. A finding that depends on consent (`access_as_user` not in the delegated list) or on assignments (a disabled `Partner.Admin`) cannot be settled from a manifest. The headline then says what was not checked, for example "consent not checked", and never promises that sign-in works. Without a saved client ID for the customer app, customer sign-in stays off until the app is saved.
   An additional address never replaces a required callback. A missing callback always stays under **Blocks sign-in**, also when a similar address is listed. **Matches** covers only the listed settings. If the customer app has no saved ID yet, compare the ID yourself with **Overview**.
4. **Check separately** covers facts outside the manifest. Verify the directory, consent, assignments, key expiry and actual sign-in or sync with the app’s guide. The check compares configuration and cannot verify access.

Microsoft Learn documents the [Microsoft Graph manifest](https://learn.microsoft.com/entra/identity-platform/reference-microsoft-graph-app-manifest), the [older Azure AD Graph fields](https://learn.microsoft.com/entra/identity-platform/azure-active-directory-graph-app-manifest-deprecation) and [Graph permission IDs](https://learn.microsoft.com/graph/permissions-reference).

## Check list

Before you install:

- [ ] STYRIMP - MSP: single tenant, `api://<client ID>`, scope `access_as_user`, `acct` on the access token, the two app roles `Partner.Admin` and `Partner.DeviceOperator`, HTTPS Web redirects for staff hosts only, delegated permissions `openid`, `profile`, `email`, `offline_access` and `access_as_user` with admin consent, secret Value and expiry noted
- [ ] `Partner.Admin` assigned to at least one person, ideally two
- [ ] STYRIMP - Partner Center: created in Partner Center **App management**, key and expiry noted
- [ ] The two client IDs differ, the tenant IDs are the same

After the first sign-in, on **Settings > App registrations**:

- [ ] Both required apps show **Configured** Yes
- [ ] Each installation secret has an expiry date, or you recorded it
- [ ] **Check secret** shows **Secret accepted by Microsoft** for both
- [ ] An assigned person who is not a Global Administrator can sign in
- [ ] Check the **Staff check** date. When upgrading from 0.4.19 or 0.4.20, sign in as a partner administrator who is a directory member within seven days before the update.
- [ ] STYRIMP - MSP shows a time under **Your current sign-in**. STYRIMP - Partner Center shows a time under **Last license or device sync** after the first sync

For customer sign-in:

- [ ] STYRIMP - Customer Portal: multitenant, HTTPS Web redirects, own enabled `access_as_user`, v2 access tokens with `acct` and `amr`, no `idtyp` in user tokens, delegated permissions reviewed
- [ ] Saved in STYRIMP with its expiry date
- [ ] Consent given in each customer directory, first person approved, **Last customer sign-in** shows a time

## How to read the guides

**Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing in these guides was tried against a live tenant. Each guide ends with what only a live tenant can confirm.
