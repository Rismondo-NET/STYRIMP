# Set up STYRIMP - MSP

Members of your partner directory use this app to sign in at `/msp`. Guests cannot use it, even with a staff role. Customers use [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md). STYRIMP - MSP is required and supplies staff roles only. Back to the [overview of all three apps](APP-REGISTRATION.md).

**Microsoft documents** marks what Microsoft's pages state. **The code implies** marks what STYRIMP's source shows but Microsoft does not say for this case. Nothing here was tried against a live tenant.

## What this app does

- Signs people in with OpenID Connect against your partner directory only (single tenant).
- Issues the access token for STYRIMP's own API, with the scope `api://<client ID>/access_as_user`. The token carries the person's app roles.
- Renews the session in the background with the secret.

When it fails, your staff cannot sign in, partner administrators included. People who sign in with their own organisation through STYRIMP - Customer Portal can continue. Restore changed app settings in Entra. For a failed secret, see [Recover over SSH](#recover-over-ssh).

## Who does it

| Task | Role in the partner directory |
| --- | --- |
| Register the app, add scope, roles, redirect address, secret | At least Application Developer. Microsoft documents this for [registering an app](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app) |
| Grant admin consent for the app's own permission | At least Cloud Application Administrator ([Grant admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)) |
| Require assignment, assign roles to people | The app's owner or at least Cloud Application Administrator ([Restrict an app](https://learn.microsoft.com/entra/identity-platform/howto-restrict-your-app-to-a-set-of-users)) |

One Cloud Application Administrator can do all of it.

## Before you start

**New apps only:** just registered, without a secret, consent or other settings. Pasting over an existing or shared app would drop its other settings. Use [Check manifest](APP-REGISTRATION.md#check-a-manifest), the [manual steps](#manual-setup) and [staged checks](APP-REGISTRATION.md#clean-up-an-existing-app) with the owner.

## Register the app

1. In your partner directory, open [Entra ID](https://entra.microsoft.com/) **> App registrations > New registration**. Register **STYRIMP - MSP**, single tenant, with **Redirect URI** empty. Copy **Application (client) ID** and **Directory (tenant) ID** from **Overview**.
2. Run `sudo ./deploy/install.sh --prepare` in the [unpacked release](INSTALL.md#install) and choose **1 MSP**, or open **Settings > App registrations > STYRIMP - MSP > Show setup**. Enter only the new client ID. Check the console and external hosts, including the port.
3. In **Manifest**, match the read-only `appId`. Choose **Copy manifest 1**, paste it over the whole text and save. This exposes the scope, sets the Web addresses, requests `acct` on access tokens and defines both staff roles. Staff need exactly one `acct` value of `0`.
4. Do the same with **Copy manifest 2** in the same app. It adds the [five delegated permissions](#permissions). If Entra refuses a save, reload the page and use [manual setup](#manual-setup) with the IDs already saved.
5. **Grant and verify consent.** With only the five approved entries listed, a Cloud Application Administrator chooses **API permissions > Grant admin consent for \<directory name>**. People cannot consent themselves once assignment is required ([Microsoft](https://learn.microsoft.com/entra/identity/enterprise-apps/application-sign-in-unexpected-user-consent-prompt)). Verify the permissions in **Enterprise apps > Permissions**. Stop on any unexpected entries or previous grants.
6. [Create the secret](#create-the-secret). Keep its Value and expiry safe.
7. In **Enterprise apps > STYRIMP - MSP > Properties**, set **Assignment required?** to **Yes** (recommended). In **Users and groups > Add user/group**, assign **Partner Admin** to yourself and a second directory member. Assign each other staff member one role. Test with an assigned member who is not a Global Administrator, as that administrator is exempt from the assignment requirement.

## Manual setup

For a new app without the manifests, follow these steps after registration, then return to consent, the secret and assignment above. On an existing app, add only missing settings after review.

1. In **Expose an API**, save `api://<client ID>` as the Application ID URI. Add and enable `access_as_user`, **Admins only**, with display name **Use STYRIMP** and description **Sign in to STYRIMP and call its API as the signed-in user**.
2. Under **Token configuration > Add optional claim > Access**, add `acct` once. Leave `api.requestedAccessTokenVersion` unchanged. STYRIMP accepts [v1 or v2 access tokens](https://learn.microsoft.com/entra/identity-platform/access-tokens#token-formats) for this app.
3. In **App roles**, create two enabled [roles for Users/Groups](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps). Use **Partner Admin** with value `Partner.Admin` for full access and **Partner Device Operator** with `Partner.DeviceOperator` for devices only. Values are case-sensitive. Describe the [rights](API.md#request-context-and-role-model) of each role.
4. Add the [redirect addresses](#redirect-addresses) in **Authentication > Add Redirect URI > Web**. Leave implicit grants and public client flows off.
5. In **API permissions > Add a permission**, choose **Microsoft Graph > Delegated permissions > OpenId permissions** for `openid`, `profile`, `email` and `offline_access`. Add this app’s delegated `access_as_user` under **My APIs**. If missing, check the [owner](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis#assign-application-owner) and enabled scope. Review any extra entries, including the default `User.Read`, before consent.

## Permissions

| API | Permission | Type | Who consents | Why |
| --- | --- | --- | --- | --- |
| STYRIMP - MSP (this app) | `access_as_user` | Delegated | Cloud Application Administrator, once, in the partner directory | The token for STYRIMP's API. It carries the roles |
| Microsoft Graph | `openid` | Delegated | The same admin consent | Sign-in |
| Microsoft Graph | `profile` | Delegated | The same admin consent | Name of the person |
| Microsoft Graph | `email` | Delegated | The same admin consent | Address of the person, if Microsoft has one |
| Microsoft Graph | `offline_access` | Delegated | The same admin consent | Session renewal without a new sign-in |
| Microsoft Graph | `User.Read`, `User.Invite.All` | Delegated | None needed | Unused by STYRIMP |

- **Microsoft documents** that the four OpenID Connect scopes are hosted on Microsoft Graph and that a v2.0 sign-in needs no `User.Read` for an ID token ([Microsoft Graph permissions reference](https://learn.microsoft.com/graph/permissions-reference)).
- STYRIMP requests all five scopes at sign-in and renewal. `profile` supplies identity claims. Email is optional. [Listing the scopes](APP-REGISTRATION.md#sign-in-requirements) makes admin consent predictable. The API scope must also be exposed and enabled.
- STYRIMP uses sign-in claims and makes no Graph call with the staff token. It uses neither the Microsoft Partner nor the Microsoft Partner Center delegated `user_impersonation` permission. Review the two resources separately with their owners.
- No application permission is needed. **Check secret** requests an app token for Microsoft Graph with the secret and reads no data. It confirms that Microsoft accepts the secret, not that sign-in or consent work. The customer import from Microsoft Graph stays paused.

## Redirect addresses

Register each exact HTTPS address as **Web**. Before installation, copy every address under **STYRIMP - MSP** from the `--prepare` sheet. If the name or port changes, repeat `--prepare` to print the corrected addresses and edit them under **Authentication > Web**. Do not paste a manifest again. On an existing installation, copy the current list from **Settings > App registrations**. Include any external address shown.

Nothing follows `azure-ad`, not even a slash. Leave the customer-only host off this app. Register that address on STYRIMP - Customer Portal.

## Create the secret

1. In the app registration open **Certificates & secrets > Client secrets > New client secret**.
2. **Description:** something you recognise later, for example `STYRIMP 2027-06`. Note it. **Expires:** choose a value. Microsoft limits a secret to 24 months and recommends less than 12 ([Add credentials](https://learn.microsoft.com/entra/identity-platform/how-to-add-credentials#add-a-credential-to-your-application)).
3. Choose **Add**. Copy the **Value** now and enter it nowhere but in STYRIMP. Note the **Secret ID** and the date in **Expires** next to the description. The Secret ID is not the secret, but it identifies this row later, when you delete it.

You see the full Value once. After you leave the page, Microsoft shows only its start.

## Enter it in STYRIMP

**First installation.** The installer asks:

| Question | Value |
| --- | --- |
| STYRIMP - MSP tenant ID | **Directory (tenant) ID** from step 1 |
| STYRIMP - MSP client ID | **Application (client) ID** from step 1 |
| STYRIMP - MSP secret | The secret **Value**, never the Secret ID |
| STYRIMP - MSP expiry with `--advanced` | The date from **Expires**, as DD.MM.YYYY. You may skip it. STYRIMP then shows "Record the expiry date" |

**Later.** Open **Settings > App registrations > STYRIMP - MSP**.

- If the installation secret has no date, choose **Record expiry date** and enter it. The secret itself stays unchanged. After a replacement the same action is called **Correct expiry date**.
- To use a new secret, choose **Replace secret**. See [Rotate the secret without downtime](#rotate-the-secret-without-downtime).

To change the client ID on 0.4.21 or later, [replace the staff app](#replace-the-staff-app). The tenant stays the same. STYRIMP never shows the secret.

## Change the MSP app on the installed version

Use these steps on 0.4.19 or 0.4.20 before upgrading, or to correct the installation settings. An active replacement takes precedence over these settings. For recovery with a replacement, see [Recover over SSH](#recover-over-ssh).

Keep the working registration and a protected backup of the installation settings until a new administrator sign-in succeeds. Allow a brief interruption while the web and API services restart. Complete any interrupted update or restore first.

1. Prepare the replacement in the same partner directory as Partner Center. Check the redirect addresses, `acct` access token claim, consent and `Partner.Admin` assignment to a directory member.
2. Check for a saved MSP secret in **Settings > App registrations**. It takes precedence over the installation secret. If one is saved, choose **Use installation secret** while the original app is still configured. If that check fails, set a valid installation secret for the original app, reload the services as in step 4 and try again. Confirm the original sign-in works before proceeding.
3. Find the [installation path and environment file](INSTALL.md#start-here). Use `sudoedit` to set `AZURE_AD_CLIENT_ID`, `AZURE_AD_CLIENT_SECRET` and `AZURE_AD_CLIENT_SECRET_EXPIRY` for the new app. Keep the single quotes around each value. Check that `AZURE_AD_TENANT_ID` and `PARTNER_CENTER_TENANT_ID` both name the partner directory where the apps are registered. Correct any mismatch before continuing.
4. With PostgreSQL running, reload the two services from the **installed** release.

   ```bash
   ROOT=/opt/styrimp   # use your installation path
   sudo STYRIMP_INSTALL_ROOT="$ROOT" bash -c '. "$STYRIMP_INSTALL_ROOT/current/deploy/lib.sh"; compose up -d --no-deps web api'
   ```

   Editing the file alone leaves the services on the old app. A full start runs the migration check before the API can start. Using `--no-deps` here keeps the current database in place and leaves all staff access checks active.
5. In a private window, sign in at `/msp/login` as a member with `Partner.Admin`. Check the new app and **Staff check** date under **Settings > App registrations**. Retry the update within seven days. If sign-in fails, restore the working settings and repeat step 4 before investigating.

## Check that it works

1. Open `https://<console host>/msp/login`, with `:<port>` after the host name if the console uses a port other than 443, and choose **Sign in with Microsoft**. Microsoft asks for your account. After the sign-in you see the partner console.
2. Open **Settings > App registrations**. On **STYRIMP - MSP**:

   - Check **Staff check** for a confirmation date. If it is missing, verify the access token claim in [manual setup](#manual-setup), then sign out and sign in again as a **Partner.Admin** who is a member of the partner directory. When upgrading from 0.4.19 or 0.4.20, confirm membership there within seven days before the update.
   - **Tenant ID** and **Client (application) ID** match **Overview** in Entra, and **Configured** shows Yes.
   - **Your current sign-in** shows when you signed in. If it says “Before this version was installed”, sign in again in a private window to see a time.
   - **Secret accepted by Microsoft** shows "Not checked by STYRIMP" for an installation secret. Choose **Check secret** to check it now. STYRIMP then requests an app token for Microsoft Graph and reads no data. This confirms the secret, not sign-in or consent. It changes nothing.
   - **Expiry** shows the date, or the card says "Next step · Record the expiry date." Then choose **Record expiry date**.

## Usual errors

| What you see | Cause | Fix |
| --- | --- | --- |
| Microsoft shows `AADSTS50011`, a redirect address mismatch | The address is missing or differs | Copy it from [Redirect addresses](#redirect-addresses). Check `https`, the port and that nothing follows `azure-ad` |
| Microsoft asks for admin approval, or shows `AADSTS65001` | A required grant may be missing | Check the exposed scope, delegated list and grants in [manual setup](#manual-setup) and [step 5](#register-the-app) |
| Microsoft shows `AADSTS50105`, the user is not assigned | Assignment is required and the person has none | Assign a role as in [step 7](#register-the-app). [Microsoft's page](https://learn.microsoft.com/troubleshoot/entra/entra-id/app-integration/error-code-aadsts50105-user-not-assigned-role) |
| This account has no access to the partner console | No recognised staff role, a second role, or an outside identity provider | Assign a [staff role](#manual-setup) to a directory member, then sign in again |
| Your staff membership could not be verified | The access token lacks a single valid `acct` claim | In **Token configuration**, add `acct` once to **Access** tokens as in [manual setup](#manual-setup), then sign in again |
| Guest accounts cannot open the partner console | The account is a guest in the partner directory | Use a partner directory member account. Customers sign in at `/` through their own organisation |
| The console signs in and then fails with 401 | Wrong audience or issuer in the token | Check that the Application ID URI is `api://<client ID>` |
| Microsoft shows `AADSTS7000215`, or STYRIMP says "Microsoft says this is not a valid secret for application …" | The Secret ID was copied instead of the Value, or the secret belongs to another app | Create a new secret and copy the **Value** |
| Microsoft shows `AADSTS7000222`, or STYRIMP says "This client secret has expired in Entra" | The secret ran out | Create a new one. If no partner administrator can sign in, [recover over SSH](#recover-over-ssh) |
| STYRIMP says "Application … was not found in tenant …" | The client ID or tenant ID on the server is wrong, or the app was deleted | Compare both IDs with **Overview** in Entra |
| Microsoft is limiting credential validation | Too many checks in a short time | Wait a few minutes, then try again |

Microsoft's wording and codes can change. Use them as a hint.

## Replace the staff app

Use **Replace secret** when only the secret changes. For a different client ID, keep the current app and its secret working and keep SSH access available.

Ask all staff to sign in once after upgrading to 0.4.21 and before switching apps, or they will get a new user record without their saved views and favourites.

If Entra gives a member listed under **Restricted or customer-linked records** a staff role on the new app, they get a new staff record after the switch and the old restriction does not carry over.

1. Set up a second single-tenant app in the same partner directory using the steps above. Check the Application ID URI, `access_as_user`, the `acct` access token claim, both staff roles, delegated permissions, admin consent and every staff Web redirect. In **Enterprise apps > Users and groups**, assign yourself Partner Admin and assign each staff member their role. STYRIMP cannot see assignments.
2. In **Settings > App registrations > STYRIMP - MSP > Replace app**, enter the new client ID, secret **Value** and expiry date. Choose **Check app**. The current app stays active. Check the proposed manifest and review the impact. **Discard preparation** cancels the change.
3. Choose **Start trial sign-in** and use your current member account. This verifies the current host only. Check the other redirects separately, including any external application proxy address. If Microsoft shows an error page, return to the console, correct the registration and start again. The trial creates no session.
4. Open **Review replacement > Review impact**. Check the list of staff still using the old sign-in ID and ask them to sign in before switching. The person who passed the trial has 15 minutes to choose **Switch app**. All staff sign in again. Customer sessions, API credentials and certificates stay in place.
5. Sign in as a member with **Partner.Admin** by the time shown on the staff login page. Without that sign-in within 30 minutes, STYRIMP automatically returns to the previous app. Keep both apps valid during this interval.
6. Verify staff access on each host. To go back later, choose **Manage replacement > Review impact**, run a trial with the previous app and choose **Restore previous app**. Otherwise choose **Finish replacement** to remove the saved previous pair. Retire the old secret and registration in Entra only when you no longer need them for rollback.

For a [reinstall with retained data](INSTALL.md#resume-inspect-and-remove) after retiring the original registration, keep the credential volume and its matching encryption key. Setup must be able to read the active replacement. If it cannot, restore them from backup or restore the original registration before retrying.

If the deadline passes before confirmation, staff sign-in and existing staff sessions stop working until the previous app is restored. Customer sign-in continues. If the automatic return stalls, check that the server can write to the credential volume. Over SSH, use `client-secrets.sh review` and then `back` for `AZURE_AD_CLIENT_SECRET` with the revision from the review.

If sign-in fails, see [SSH recovery](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable). Versions 0.4.19 and 0.4.20 always use the original staff app, even after Finish.

## Rotate the secret without downtime

Do this before the expiry date. STYRIMP reminds partner administrators from 30 days before a known date.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/secret-rotation-dark.svg">
  <img alt="Timeline in four steps: create a second secret, replace it in STYRIMP, check a new sign-in or sync after the replacement, delete the old secret" src="images/secret-rotation-light.svg">
</picture>

Before you start, open **Certificates & secrets > Client secrets** and find the row of the secret STYRIMP uses now. Identify it by its description and Secret ID from your notes. An app used by other software too can have secrets that are not STYRIMP's: never touch those.

1. **Create a second secret** in Entra as in [Create the secret](#create-the-secret). Note its description, Secret ID and expiry. Do not delete the old one. Both are valid now.
2. **Replace it in STYRIMP.** Open **Settings > App registrations > STYRIMP - MSP > Replace secret**. Paste the Value and enter the expiry date. STYRIMP checks the secret with Microsoft first. If Microsoft refuses it, the old secret stays in use and STYRIMP says why. The client ID stays the same.
3. **See that access works.** Keep your current STYRIMP session open: it is your way back. Open a private browser window, sign in there and open **Settings > App registrations**. Wait until **Your current sign-in** shows a time in that window. Running sessions renew with the new secret without a restart. If the sign-in fails, use the open session to choose **Use installation secret** or replace the secret again.
4. **Delete the old secret** in Entra, only after step 3 worked: **Certificates & secrets > Client secrets**, the row whose description and Secret ID you noted for the old secret, **Delete**. If you cannot tell for certain which row it is, leave it and let it expire.

For the original app without a pending replacement, as long as the old installation secret still exists in Entra, **Use installation secret** switches back to it after a check. Once you deleted it in step 4, that way is gone, and STYRIMP keeps the new secret. A replaced secret stays in STYRIMP's encrypted store. The installation file on the server still holds the old value, which then no longer works.

## Recover over SSH

Use this when no partner administrator can sign in because this app's secret is expired, deleted or wrong. Someone with SSH access and `sudo` on the STYRIMP server does it. Docker and the database must run. The web console need not.

1. **Create a new secret** in Entra as in [Create the secret](#create-the-secret). Entra is still reachable: the problem is only STYRIMP's copy.
2. **Connect** to the STYRIMP server with an interactive SSH session.
3. **Set the installation path.** Use the folder of your installation. Every command below passes it to the script as `STYRIMP_INSTALL_ROOT`. Without it the script picks the standard folder, even when you start it from another one.

   ```bash
   ROOT=/opt/styrimp   # the installation path, see "Start here" in INSTALL.md
   ```

4. **Replace the secret.** Write the expiry date as a UTC time. Use the date from **Expires** at 00:00 UTC. The reminder then comes a little early, never late.

   ```bash
   sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" replace AZURE_AD_CLIENT_SECRET \
     --expires-at 2027-06-30T00:00:00Z --reason "Restore staff sign-in"
   ```

   If the script says "STYRIMP is not installed in …", the path is wrong. If `sudo` refuses to set the variable, its policy forbids it. Ask whoever manages `sudo` on the server.

   The script asks for the Value twice without showing it. Never put the Value in the command, the shell history or the reason. STYRIMP checks the secret with Microsoft before it uses it, and writes an audit event with your reason.

5. **Sign in.** Then open **Settings > App registrations** and check that **Your current sign-in** on **STYRIMP - MSP** shows the time of that sign-in.

### What each clear removes

`replace` is the normal recovery. A single-key `clear` is refused while the app has a prepared, active or finished replacement. Use `clear-app` with that key to restore the original app first. See [app recovery](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable). Run it the same way, for example:

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear AZURE_AD_CLIENT_SECRET \
  --reason "Return to the installation secret"
```

| Command | Removes | Afterwards |
| --- | --- | --- |
| `clear AZURE_AD_CLIENT_SECRET` | The replaced secret of STYRIMP - MSP | The installation secret applies. Sign-in works only if it still exists in Entra and has not expired |
| `clear PARTNER_CENTER_CLIENT_SECRET` | The replaced secret of STYRIMP - Partner Center | The installation secret applies |
| `clear CUSTOMER_PORTAL_CLIENT_SECRET` | The saved STYRIMP - Customer Portal app, client ID and secret. Also works when its file is unreadable | The server's Customer Portal pair applies. Without one, organisation sign-in is off |
| `clear-app KEY` | Only the selected app replacement | Original app, including its saved override |
| `clear apps` | Partner Center and Customer Portal replacements | Original apps, including saved overrides |
| `clear all` | Whole-app replacements and all three: the replaced secrets of STYRIMP - MSP and STYRIMP - Partner Center, and the saved STYRIMP - Customer Portal app. Also the accounting token, but only if it cannot be read | Installation values for all three. Without a server pair for the Customer Portal, organisation sign-in is off |

Use `clear all` only when STYRIMP reports the store of STYRIMP - MSP and STYRIMP - Partner Center as unreadable. A single `clear` refuses that store, `clear all` is the only way out. Have this at hand before you run it:

- Installation secrets of STYRIMP - MSP and STYRIMP - Partner Center that still exist in Entra and have not expired, or new secrets to `replace` right after.
- For STYRIMP - Customer Portal: its client ID, a valid secret Value and its expiry date, to save the app again under **Settings > Customer sign-in**. Approvals and roles stay.
- The unchanged `CLIENT_SECRETS_ENCRYPTION_KEY` in the environment file, and ideally a recent backup of the encrypted credentials ([Back up and restore encrypted credentials](INSTALL.md#back-up-and-restore-encrypted-credentials)).

The `replace` command keeps the MSP client ID and all tenant IDs unchanged. The separate [app recovery commands](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) can change the active app. If the app itself was deleted in Entra, nothing in STYRIMP can bring it back.

[Recover over SSH when sign-in is unavailable](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable) in the installation guide has the full reference.

## What only a live tenant can confirm

- Check that one real MSP access token carries exactly one `oid` matching the member’s directory object ID. Keep the token private.
- That a real MSP access token includes `acct` after setup, and how the `idp` claim identifies federated members.
- Whether an assigned member without Global Administrator rights can sign in without another prompt after **Assignment required? Yes**.
- Microsoft's exact menu names, messages and error codes.
