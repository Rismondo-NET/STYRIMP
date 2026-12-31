# Installing STYRIMP

## Start here

Set `ROOT` in each guest shell before using the commands below. New installations
use the first line. For an existing installation, use its original directory.

```bash
ROOT=/opt/styrimp
# For an earlier installation use this instead
# ROOT=/opt/skye
```

See [names in older installations](#names-in-older-installations) if you are not sure.

Use a dedicated Linux VM. Run every operation inside
that guest. A system container with working local Docker also
works. In a system container (LXC), run `sudo ./deploy/install-docker.sh` first. It installs Docker Engine
from download.docker.com and starts a test container. The container needs nesting, and keyctl if it is unprivileged.
If Docker cannot run there, use a dedicated Linux VM from your hosting team.
The following are supported installer targets and capacity recommendations.
Installation, backup, restore and removal were rehearsed on x86-64 in system containers with
Debian 12 and 13, Ubuntu 22.04, 24.04 and 26.04, AlmaLinux 9 and Rocky Linux 9. The
upgrade from 0.2.0 and the rollback were rehearsed on Ubuntu 24.04 and Rocky Linux 9.
Virtual machines were not rehearsed. RHEL and ARM64 have automated tests only. Test your own Microsoft access after the installation.

| Have this ready | What to check |
| --- | --- |
| Guest OS | RHEL, Rocky Linux or AlmaLinux 9, Debian 12 or 13, Ubuntu 22.04, 24.04 or 26.04, on x86-64 or ARM64 |
| Capacity | At least 2 vCPUs and 4 GiB RAM. Start with 20 GiB disk or more. Leave at least 4 GiB free for Docker and its image store, including the containerd root if separate, and 1 GiB under the installation path. Allow extra for builds, two releases, uploads and backups. |
| Access | Guest root via sudo. Use systemd, OpenSSL 3, Python 3.9+ at /usr/bin/python3 with Europe/Vienna time zone data, Bash and the standard Linux utilities. Use local Docker Engine with the Compose plugin and default context. Use one installation per guest. |
| Network | A DNS name such as console.example.org pointing to the guest. Reserve two TCP ports, normally 443 for HTTPS and 80 for HTTP redirects. Caddy publishes both on all guest interfaces. Docker can change guest firewall rules when publishing ports. Confirm the intended reachability before continuing. PostgreSQL, API and web remain internal. |
| Downloads | DNS and outbound HTTPS to auth.docker.io, registry-1.docker.io, production.cloudflare.docker.com, mcr.microsoft.com, api.nuget.org, registry.npmjs.org and their image or package delivery endpoints. Optional Docker setup also needs download.docker.com and the guest OS package mirrors. |
| Runtime and updates | HTTPS to login.microsoftonline.com, graph.microsoft.com and api.partnercenter.microsoft.com. Optional Azure costs sync and Microsoft invoices also require HTTPS to Microsoft storage: `*.blob.core.windows.net`, `*.dfs.core.windows.net`, `*.blob.storage.azure.net` and `*.dfs.storage.azure.net`, or to Azure Front Door: `*.azurefd.net`. For downloads and updates allow github.com, api.github.com, release-assets.githubusercontent.com and objects.githubusercontent.com. |
| Backups | Arrange restricted off-guest storage for the database, uploads, encrypted credentials and matching configuration with its encryption key. Daily backups start disabled. Plan space for at least twice the latest set plus 512 MiB, minimum 1 GiB, and test restoration before onboarding customers. |
| Trust and identity | Have a CA certificate chain and matching private key or a password-protected PFX. Internal TLS is for labs. Arrange for an administrator to [register the apps](APP-REGISTRATION.md), grant consent and assign users after you print the addresses. |

### Names in older installations

STYRIMP was called Skye Platform earlier. Releases up to 0.2.0 still used that name
for folders, settings and containers. The scripts detect the original installation
or unfinished setup automatically.
A root containing `skye.env` keeps that file, the `skye` Compose project, its
network and volumes, and the original database and user. Never rename the file,
move volumes or run a second installation alongside it. New installations use
`styrimp.env` and project `styrimp`. References to the environment file below
mean the file already in that directory.

For a custom directory or if both default directories hold installations, set
`ROOT` to the intended absolute path and put `STYRIMP_INSTALL_ROOT="$ROOT"`
immediately after `sudo` in every deployment command, including the installer
and `./deploy/status.sh`. For example,
`sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --check`. The scripts refuse to
guess between two installations. Old answers and host overrides with the
`SKYE_` prefix still work. Supply one spelling per setting. Conflicting answers
or host overrides stop the operation. Settings in the environment file switch
to the new spelling individually when saved. Leave existing keys in place
during an update so the old release can restart after a failed trial.

### App registrations for installation and customer access

Use [new app manifests](APP-REGISTRATION.md#new-app-manifests) for [MSP](APP-MSP.md) and, when needed, [Customer Portal](APP-CUSTOMER-PORTAL.md). Create [Partner Center](APP-PARTNER-CENTER.md) in App management. Keep the three client IDs separate. Staff use `/msp`. [Prepare before updating](#before-updating-to-0421-or-later).

**New apps only:** just registered, without a secret, consent or other settings. Pasting over an existing or shared app would drop its other settings. Use [Check manifest](APP-REGISTRATION.md#check-a-manifest) and the [manual review](APP-REGISTRATION.md#clean-up-an-existing-app).

### Set up customer organisation sign-in

In **Settings > Customer sign-in > Set up customer app**, follow the [Customer Portal guide](APP-CUSTOMER-PORTAL.md). Check the Web addresses, choose **Enter app details**, then **Check and save** with the client ID, secret Value and expiry. STYRIMP verifies the pair with Microsoft and uses it immediately.

In **Settings > App registrations**, **Replace secret** keeps the client ID.
**Replace app** ends customer organisation sessions when you switch. Obtain consent again in each organisation.
The saved pair takes precedence over both installation values. **Use installation values**
checks those values before switching back. Without an installation pair, **Remove app**
turns off customer organisation sign-in. Approvals and roles stay in place.
Leave the app unset in both places for staff sign-in only.

Alternatively, set both values on the server. The API and web service receive the pair.
On an installed server, open the environment file with
`sudoedit "$ROOT/styrimp.env"` (`$ROOT/skye.env` on an upgraded
installation). Add both lines, each value in single quotes:

```text
CUSTOMER_PORTAL_CLIENT_ID='<client ID>'
CUSTOMER_PORTAL_CLIENT_SECRET='<secret value>'
```

Then restart the two services from the installed release:

```bash
cd "$ROOT/current/deploy"
sudo STYRIMP_INSTALL_ROOT="$ROOT" bash -c '. ./lib.sh; compose up -d --no-deps web api'
```

The console is unavailable for a few seconds. If there is no saved app, turn the option off by emptying both
values and repeating the restart. People, roles and decisions stay stored.

Use a separate web app for accounts in any organisational directory. [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md) lists every step, including
the redirect address for each console host, the token settings and the consent of the
customer's administrator. Keep the existing staff callback.
Turn on sign-in for the customer before sending the consent link to their administrator. Each user still needs partner approval and a role.

### Permissions by feature

| Feature | Access to configure |
| --- | --- |
| Staff and customer sign-in | Each app needs its own enabled `api://<client ID>/access_as_user`, exact HTTPS **Web** callbacks and the `acct` access token claim. Guests cannot sign in. Customer Portal requires v2 access tokens, `mfa` in `amr` and no `idtyp` in user tokens. |
| Sign-in and renewal | Both apps request their own delegated scope and `openid`, `profile`, `email` and `offline_access` dynamically. Email is optional. [List the scopes for admin consent](APP-REGISTRATION.md#sign-in-requirements). Verify grants in the partner directory for MSP and in each customer directory for Customer Portal. |
| Sign-in and client secret validation | Neither needs a Microsoft Graph application permission. Validation requests a token without reading data. Sign-in uses neither `User.Read` nor `User.Invite.All`. |
| License price lists | [Manual upload](PRICE-LISTS.md) only. No app permission needed. |
| Customer lookup, licence catalogue and subscription discovery, Azure inventory | In a direct-bill or indirect-provider CSP account, follow [Partner Center API setup](https://learn.microsoft.com/partner-center/developer/set-up-api-access-in-partner-center). Under **Settings > Account settings > App management**, register STYRIMP - Partner Center for Partner Center API access. Use its registered client ID and key as the Partner Center values in the installer. The adapter requests `https://api.partnercenter.microsoft.com/.default` with client credentials to read customers, products, SKUs, availability, subscriptions and Azure entitlements. |
| Autopilot inventory and jobs | STYRIMP - Partner Center reads device batches, devices and job status. Enabling writes also allows device registration, removal and profile updates. Microsoft documents [new batch upload](https://learn.microsoft.com/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer) with App+User authentication. STYRIMP uses app-only authentication, which is not confirmed for these calls. Leave writes disabled until verified. |

Partner Center uses client credentials only. No delegated permission is needed.
[Review existing grants](APP-REGISTRATION.md#clean-up-an-existing-app) before changes.
A successful token request alone
does not verify any Partner Center operation. See Microsoft’s guides to [exposing an API](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis),
[app roles](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps)
and [admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent).

### Optional Graph access

| Feature | App | API | Type | Permission | Consent |
| --- | --- | --- | --- | --- | --- |
| Azure usage sync or Microsoft invoice import | STYRIMP - Partner Center | Microsoft Graph | Application | `PartnerBilling.Read.All` | Partner tenant administrator with Privileged Role Administrator or Global Administrator |

This grants read-only billing access for the entire partner account. Both features
share this grant and use a Graph token separate from the Partner Center token.
Enable and verify [Azure costs](AZURE-COSTS.md) and [Microsoft invoices](PARTNER-INVOICES.md)
independently. Live behaviour has not been verified.

## Install

1. Download **styrimp-X.Y.Z.tgz** and its **.sha256** asset from the
   [GitHub releases](https://github.com/Rismondo-NET/STYRIMP/releases). Skip
   GitHub’s automatic source archives. Replace X.Y.Z with the release version.
   For 0.4.20 and earlier, use `.tar.gz` in place of `.tgz`.
   Verify the digest before extracting. Stop on any mismatch and obtain a fresh
   copy from the trusted release. Keep this directory until installation succeeds.

   ```bash
   sha256sum -c styrimp-X.Y.Z.tgz.sha256 &&
     tar -xzf styrimp-X.Y.Z.tgz &&
     cd styrimp-X.Y.Z &&
     sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --prepare
   ```

2. **Passed** means the probe succeeded. Review **attention** and fix every
   **blocked** check. On a VM missing Docker, add `--install-docker` to both
   commands. This first step installs nothing. Enter the console DNS name.
   Setup uses HTTPS port 443 and HTTP port 80. For an occupied port, enter
   another or free it and type **check again**. For a different application proxy
   name, a separate customer name or custom ports, use `--prepare --advanced`.
   Select a port by number to edit it. Setup saves the addresses. Repeat
   `--prepare` to correct them.
3. [Register the apps](APP-REGISTRATION.md). At the manifest prompt select the new app and enter its client ID. For sign-in apps save manifest 1, then manifest 2. Press Enter to finish or skip. Keep IDs, secret values and expiry dates safe. Customer Portal can wait.
4. Run `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh`. On a VM missing Docker,
   add `--install-docker`. Review the Docker repository, packages and service change
   before confirming. This step may leave packages and a running Docker service
   after interruption.
5. Press Enter to continue with the saved answers. Choose **pem** or **pfx**
   for your CA certificate. Choose **internal** only for a lab. Enter the partner
   tenant ID, then the client ID and secret for each app. Both use the same
   directory. Compare the summary addresses with Entra. Type a numbered item
   to edit it, **cancel** to discard saved answers or **install** to approve the
   listed exposure, files, downloads and services.

Add `--advanced` to the installation command to enter expiry dates (DD.MM.YYYY),
additional host names, device and job settings, release source, GitHub token,
encryption key or the Customer Portal app. You can also edit both ports by
number in the advanced summary. By default setup generates the encryption
key, leaves device changes off, starts background jobs and uses public releases.
Record missing expiry dates in **Settings > App registrations** to get reminders.

For a read-only check, use `--check` instead of `--prepare`. Both check guest
connectivity to the main build hosts without downloading images or proving
access from inside a build. Both test HTTPS to Microsoft for sign-in, Graph and
Partner Center without sending app credentials. Failures there are warnings.
With `--check --config /root/answers.env`, setup checks the supplied ports and
compares the console DNS record with guest addresses. A busy default port can
block `--check`. Guided setup lets you choose another.

Setup warns if the console name does not resolve, points elsewhere or
resolves only to loopback addresses or entries in `/etc/hosts`.
A proxy or NAT can explain a different address. Check that the name works
from a browser on the intended network.

Guided setup requests a token from `login.microsoftonline.com` as soon as
you enter each required app’s secret. It uses the Graph scope for STYRIMP - MSP
and the Partner Center scope for STYRIMP - Partner Center. Before installing,
make sure **acct** is in the MSP app’s **access tokens**. Without it every
administrator is refused. The token check cannot verify this claim, staff roles,
consent or Partner Center access.

If Microsoft rejects a secret, the client ID may belong to another app.
Paste the replacement at the prompt, which hides what you enter. Type **client**
to correct the ID or **tenant** to correct the shared directory. If both client IDs
are already saved in reverse, type **swap** when offered. For MSP, use the
secret **Value**. For Partner Center, use the **Key** from App management.
If you supplied an expiry date, setup asks for the new secret’s date.
Changing the directory rechecks both apps once you have entered their secrets.

A new registration or consent change may take time to reach Microsoft.
If Microsoft cannot find the requested service, check the tenant ID. For MSP,
verify consent. For Partner Center, check the web app in **App management**. Press Enter to retry, type **later** to pause or **back** to
correct a value.

The check connects directly and ignores proxy settings. If Microsoft is
unreachable or the response is inconclusive, guided setup retries only the
unchecked apps when you type **install**. If you correct a value at this
point, review the summary again. If a check still cannot finish, setup
warns you and continues. Sign in and open **Overview > Find customers**
to check access after installation.

### Unattended installation

Copy `deploy/answers.env.example` to a mode 0600 file outside the release.
Keep private keys and exports outside the release too. Fill in the same keys
and run the following from the extracted release. The command accepts the
settings and defaults without prompting. It checks both required apps after the
summary and stops on a known invalid tenant, client ID or secret. Optional keys
work without `--advanced`. Adding `--install-docker` also approves
the Docker repository, packages and service changes. Remove the answers file
securely after success. Set `STYRIMP_HOSTNAME` explicitly. Setup reads answers
from the file and ignores exported answer variables. Unknown keys stop setup.
Set `STYRIMP_TLS_MODE` explicitly. For compatibility, unattended setup warns
and uses the lab certificate if this setting is missing or empty.
A shared client ID for both apps raises a warning in unattended mode for
compatibility with 0.1.1. Guided setup requires separate IDs. Replace expired
certificates and include all configured DNS names before retrying. At a
certificate prompt type **review** to edit the name or certificate mode.
When editing a review item, Enter keeps the current value, including secrets.
Type **none** to clear the external DNS name or update token, or to replace a
supplied encryption key with a generated one during initial setup.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --config /root/answers.env --non-interactive
```

### First sign-in and first task

Save a protected copy of `$ROOT/styrimp.env` off the guest now. If setup
generated the encryption key, this file holds its only copy.

1. **Machine installed** means the API checked PostgreSQL and storage, the
   web login page answered from Caddy and setup installed the host helpers.
   **Waiting for first sign-in** means there is no recorded administrator
   sign-in for this MSP app and partner directory yet.
2. For internal TLS, obtain the public root over a trusted guest session.
   Compare its SHA-256 fingerprint with the installer output before trusting
   the public root on a lab client. Check the browser certificate chain and
   name. Never bypass a trust warning or export the CA private key.

   ```bash
   ROOT="${ROOT:-/opt/styrimp}"
   sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/certificate-reload.sh" authority > styrimp-root.crt
   openssl x509 -in styrimp-root.crt -noout -fingerprint -sha256
   ```

3. Sign in as a member with **Partner.Admin** at the printed `/msp/login`
   address. If sign-in fails, see [the usual errors](APP-MSP.md#usual-errors).
4. On **Overview**, choose **Find customers**. Check the tenant before adding
   your first authorised customer. Leave device changes off. This saves the
   result of the Partner Center verification.
5. Daily backups start disabled. Turn them on in **Settings > Backups** and
   arrange secure off-guest copies.

### Resume, inspect and remove

**During the questions**, run the same command again. Setup shows when the
answers were saved. Press Enter to reuse them or type **restart** to start
over. Setup rechecks the saved answers. Supply secrets and the PFX password
again. With `--advanced`, press Enter to keep each suggestion and re-enter
expiry dates, a GitHub token or a custom encryption key if used. None of these
sensitive values or dates go into the draft.

Guided setup saves each accepted non-secret answer in `/var/lib/styrimp-setup`
(mode 0700), in a root-only file (0600) per installation path. It ignores
damaged or unsafe files. **cancel** at the summary,
handover to the installation journal and confirmed removal clear the draft.
`--check`, `--config` and `--non-interactive` ignore it. A successful handover removes it.

For a failed build or start, inspect the reported step. The private command
tail in `$ROOT/.updater/failure-private.log` is root-only and may contain
sensitive output. A failed start or readiness check includes recent logs from
migrate, API, web and Caddy when available. Never share this file. A successful installation removes it.
Rerun the same verified release to resume. Setup ignores new answers on
resume and reuses the saved configuration, keys and database. It rechecks
both saved app credentials. If Microsoft rejects one, rerun without
`--non-interactive` to correct the rejected field. For an unknown application,
check both the tenant ID and the client ID. Type **cancel** to keep the saved
answers and resume later. If Microsoft reports a consent or service lookup
problem during resume, setup warns you and continues with the saved settings.
Verify the directory, MSP consent and Partner Center web app before use. When reinstalling over
retained data, an invalid or expired bootstrap secret produces a warning
because the console may hold a newer secret. Tenant errors still stop setup.

If Microsoft cannot find the original MSP or Partner Center registration or
reports it disabled, setup checks for an active replacement for that app.
This check runs after the matching image is built or loaded and before services
start. With a readable replacement, setup warns you and continues. It does
not test the replacement with Microsoft. A preparation or an unconfirmed MSP
switch is insufficient. If the check fails, setup names the file with the saved
settings. Correct a wrong client ID there. Setup does not ask for it in this case.
A refusal stays on record across retries and a plain uninstall until Microsoft
finds the app or you change its ID. If the server cannot reach Microsoft directly
or Microsoft reports a service lookup problem, verify in Entra that the app is active, delete `$ROOT/.updater/refused-apps` and retry.
If the ID is right, restore or re-enable the original registration, or recover the matching credential
volume and encryption key from backup. Retry the same release. After setup,
sign in as **Partner.Admin** and verify Partner Center access.

After building, low build space and unavailable build hosts are warnings.
A configured proxy or registry mirror may satisfy a download even when the
direct check fails.

For other incorrect answers, use the removal command below. Plain removal preserves
saved answers. To discard them, first verify backups, then use **--delete-data**
and both confirmations. This erases live data. Start again with corrected answers.
For a failed 0.1.1 certificate step, use plain removal to clear the listed
leftovers. The installer checks each release for STYRIMP's Compose file
before removing certificates. If 0.1.1 wrote its configuration but never
built a running stack, verify that you need no live data, then run
`sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/uninstall.sh --delete-data` from the extracted new release.
A failed build has no running database for an upgrade backup.

**Running 0.1.1 installations** must first run `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/update.sh`
from this release before they can use plain uninstall. The original installer
cannot reinstall retained data. If you intend to erase live data instead,
verify your off-guest backup before using **--delete-data**.

Run these from the extracted release, including when the current link is missing.
The commands include `STYRIMP_INSTALL_ROOT="$ROOT"`. On a standard installation it changes nothing.
On a custom path or with two installations it selects the folder.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/status.sh
sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/diagnostics.sh
sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/uninstall.sh
```

Status reports version, service states, local readiness, served certificate
expiry, latest backup dump timestamp and unfinished journals. On a completed
installation it checks saved Microsoft results without contacting Microsoft.
This uses the installed API image even when the API service is stopped.
While waiting for the first sign-in, status prints the full staff sign-in address.
The address stays out of the diagnostics file. After an administrator signs in,
status shows the UTC date and waits for a saved Partner Center result.
**Microsoft apps connected** shows both UTC dates once the database holds
an administrator sign-in for the current MSP app since its latest activation
and a successful customer verification, license sync or device sync. After
switching or returning to an app, sign in again as **Partner.Admin**. While
a switch is unconfirmed or the active app cannot be read, status reports
that the result is unavailable. Just viewing the customer
list can update Overview in memory, so status may still be waiting. The dates
describe past successes. They do not guarantee that credentials still work.
If the database check fails, status reports that the result is unavailable.

A dump alone does not establish that the full backup set passed verification.
Diagnostics
writes a root-only JSON report under `.updater/`. The only allowed configuration
field is the version. The report excludes raw logs and private command output.
Inspect the report before sharing. Never send the answers, environment or raw logs.

Before removal, finish recovery, stop user work and verify an off-guest backup.
Review the printed list and type **uninstall**. This removes the installed stack,
installed units and release code. Docker, images, volumes, certificates,
configuration, maintenance records and backups remain. To return, extract the
same version and run `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh`. For an offline reinstall with a matching private bundle,
run `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --images FILE` and replace FILE with the matching
bundle path. Keep its checksum alongside the bundle.
It reuses the saved configuration, certificates and volumes. Once the stack is
running, use the newer release’s `deploy/update.sh` so its backup runs before
migration. Never reinstall an older release. An installation journal permits
removal, but other maintenance journals require recovery first. To erase live data too,
run `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/uninstall.sh --delete-data` from the extracted archive and
confirm **uninstall**, then **DELETE DATA**. This irreversibly removes the
listed volumes, configuration, certificates and maintenance records. Backups
remain sensitive even after deletion. Keep them protected. If deletion stops,
repeat the same command with **--delete-data** and both confirmations.
Docker must be available to verify that the volumes are gone. Keep the
configuration and encryption key intact until that verification succeeds.
If the first setup stopped during configuration or Docker package installation,
you can discard the initial files without Docker. In that case the installer
cannot check volumes. This exception never applies to retained data.
Inspect any configuration copies the installer lists as kept, including
copies ending in `.env.backup`. They may contain secrets. Protect them like the original.

The following paths are relative to `$ROOT`.

| Path | Contents |
| --- | --- |
| `styrimp.env` (original filename on upgrades) | Configuration and secrets (mode 0600). Database and session secrets are generated. |
| `releases/<version>/`, `current` | Installed releases and the active one |
| `certs/` | The HTTPS certificate and key |
| `backups/` | Database, file and configuration backups |
| `update/` | Host status, coordination locks and the API's request inbox |
| `.updater/` | Root-only helper, verified archive, transaction scripts and recovery journal |

## Install or update without a local build

Public releases provide the source archive and checksum only. Install and
update from source with the default local build. ARM64 always uses this path.

The following instructions apply only to private releases with a matching
Linux amd64 companion prerelease containing the API, web, PostgreSQL and Caddy images. The guest still needs
the prerequisites above, including a working local Docker Engine and Compose
plugin. Prepare them before disconnecting. Allow at least 6 GiB free for Docker
and its image store, 4 GiB in `/var/tmp` for verification, and room for backups.

On an internet-connected machine signed into GitHub CLI with read access to
your private fork, replace `X.Y.Z` with the release version and set `repo` to that fork. Use an empty
directory. Download the two installation files from each tag, keeping their original names.
From 0.4.2 on, the companion tag also provides `styrimp-sources-X.Y.Z-amd64.tar` and its checksum for the matching
source packages, recipes, image digests and license texts. Installation does not require these two files.
For 0.4.20 and earlier, replace `.tgz` with `.tar.gz` in the source archive commands below.
The image bundle keeps its `.tar.gz` name.

```bash
version=X.Y.Z
repo=OWNER/REPOSITORY
gh release download "v$version" --repo "$repo" --pattern "styrimp-$version.tgz*"
gh release download "images-v$version" --repo "$repo" --pattern "styrimp-images-$version-amd64.tar.gz*"
```

Transfer all four files together to a trusted directory on the guest. The
checksums detect corruption. Only accept files from the trusted release source.
In that directory, verify both files before extracting the application release.
Stop if either check fails and download the files again.

```bash
version=X.Y.Z
bundle="$PWD/styrimp-images-$version-amd64.tar.gz"
sha256sum -c "styrimp-$version.tgz.sha256" &&
  sha256sum -c "$bundle.sha256" &&
  tar -xzf "styrimp-$version.tgz" &&
  cd "styrimp-$version"
```

For a **new guest**, follow the installation steps above with
`sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --images "$bundle"`. For an **existing installation**,
schedule a maintenance window, review [manual updates](#update-manually), then run
`sudo ./deploy/update.sh --images "$bundle"`. Keep the files until the operation
finishes. An interrupted installation continues with the same command. Use [update recovery](#recover-an-interrupted-update) after an
interruption. A journalled update can resume without the original bundle.

To change the bundle during installation recovery, rerun the installer with
`--images FILE`. A different path loads the replacement bundle. Repeating the
same path after a successful load resumes startup without loading the images
again. If the load itself was interrupted, setup retries it.
If the bundle is missing or damaged, `sudo STYRIMP_INSTALL_ROOT="$ROOT" ./deploy/install.sh --build` forgets
the saved path and retries the local build using internet access. Choose one
of these options per run. Both preserve the saved configuration and keys.

The default online path uses exact PostgreSQL and Caddy version tags without
checking their digests. Only bundles verify those images against `images.lock`.
Dockerfile base images are pinned by digest for local and CI builds.

The guest needs no image registry or package feed for this path. Microsoft
sign-in, Graph and Partner Center still require network access. Console update
checks and downloads need GitHub. Installing a console update still uses a
local build and needs the registries and package feeds. Use a matching manual
bundle for each disconnected update.

## Certificates

The installer accepts a PEM certificate chain and key, a PFX file, or `internal` (Caddy's own CA, which browsers do not trust; for labs only). To replace it after installation, sign in as **Partner.Admin**.

1. In **Settings > Certificate**, select **Replace certificate**. Choose a PFX
   and enter its password, or choose a leaf-first PEM chain and a separate
   unencrypted PEM key. The certificate file can be up to 1 MiB and the
   PEM key up to 32 KiB. Include all configured host names and the issuing certificates.
2. Select **Check certificate**. Review the DNS names, issuer, expiry and
   fingerprint. This check makes no changes.
3. Select **Install certificate** and check **Latest deployment**. The host
   checks the listener and attempts to restore the previous pair on failure.
   If a response is lost, check the latest deployment before trying again.

For an internally issued certificate, choose **Use internal certificate** in
**Settings > Certificate** and confirm the warning. Browsers may block access.
Ensure browsers, proxy connectors and connected services such as VERNIMP trust
Caddy’s local authority first. Caddy issues and renews the leaf. The host checks
every configured name against that authority before retiring the previous pair.
Only a signed-in partner administrator can request this switch.

For SSH recovery when the console is inaccessible, use the same host installer.

```bash
sudo "$ROOT/current/deploy/certificate.sh" pem /path/fullchain.pem /path/private.key
sudo "$ROOT/current/deploy/certificate.sh" pfx /path/certificate.pfx
```

Use a certificate issued by your internal CA or a public CA for the console host name.

### Connect VERNIMP

1. Use the internal HTTPS address that reaches Caddy directly, for example
   `https://console.example.test/api/v1/platform-certificate`. Keep TLS verification
   enabled. For internal TLS, trust the installation's CA at the client first.
   An application proxy that demands interactive sign-in cannot use this bearer.
2. As **Partner.Admin**, open **Settings > Certificate**. Check the served names,
   issuer, expiry and latest deployment. The page warns from 30 days before expiry.
   The internal certificate renews itself and shows no warning. In **Settings > API access**,
   create a named credential that may read and replace the certificate. An expiry is optional.
   Copy the token once into the manager's secret store. For monitoring,
   grant only read access. Rotate by creating a replacement before revoking the old one.
   Delete a revoked or expired credential to remove it from the list.
3. In VERNIMP, add this console as a system with that token. VERNIMP reads the
   current fingerprint and instance ID, submits the PFX and polls the same UUID
   until the listener confirms installation. See [the certificate API](API.md#console-certificate).
   Include the console name and any external and customer DNS names.

### Host activation and recovery

Use Python 3.9 or later, OpenSSL 3 and systemd on the Docker host. No new
configuration value is required. Fresh installs and the new release's
`deploy/update.sh` prepare the existing root-owned `update/` exchange and install
`styrimp-certificate.path` and `styrimp-certificate.service`. For the first upgrade
from a release whose installed updater does not know these units, run the new
release's manual update script. If that older updater already installed the release,
run the current release's `deploy/update.sh --force` during maintenance.

The API checks the PFX or PEM files in memory and writes a mode 0600 PEM hand-over in the
restricted inbox. The host claims it, removes the hand-over and checks the pair,
chain, names and expected fingerprint again while holding the maintenance lock.
Keep the exchange and the private updater directory on the same filesystem.
The API has no access to the Docker socket, installed keys or host configuration.

The host stages the complete pair in the inactive slot under `certs/`. A durable
`active` selector switches the pair together, including the first transition
from internal TLS. The host mirrors the setting in the environment file. Caddy's admin
socket lives only inside its container at `/run/caddy-admin.sock`. A forced reload
preserves existing connections without a network admin listener. The host checks
fresh TLS connections on loopback with SNI before retiring the previous pair.
If the check fails it reselects the previous pair, reloads and checks it.
The SSH commands above share the same lock, switch and recovery journal.
Use `certificate.sh internal` only for lab recovery. Caddy issues that certificate
during activation, so there is no replacement leaf to preview or confirm in advance.

The service runs at boot to settle an interrupted switch. If the result is
`failed`, check the certificate from a separate connection and inspect Caddy
and the host units. Keep the selector, pairs and journal in place. Correct
the cause, then restart recovery and its watcher.

```bash
sudo systemctl status styrimp-certificate.service styrimp-certificate.path
sudo journalctl -u styrimp-certificate.service -n 40
sudo systemctl reset-failed styrimp-certificate.service styrimp-certificate.path
sudo systemctl start styrimp-certificate.service styrimp-certificate.path
```

## Publishing through Microsoft Entra application proxy

The console signs users in itself (OpenID Connect), so every URL users reach it by must be known to the console and registered as a redirect URI. Sign-in URLs are built from the host name of each request; Caddy serves only the configured host names.

If customers use their own organisations’ accounts on the same host as staff,
see [the two proxy apps](APP-CUSTOMER-PORTAL.md#with-entra-application-proxy).
The proxy prompt covers pages under `/msp`, including the staff sign-in page
at `/msp/login`. The addresses Microsoft returns to after sign-in and everything under `/api`
stay reachable through `/` with passthrough. STYRIMP protects data and
actions there with its own sign-in and role checks.

To put the prompt in front of the whole administration, publish the entire
console host with pre-authentication and a [separate customer host](#optional-customer-host-name)
with passthrough. In one browser you can sign in to only one account per host
name. Signing in as someone else on that name replaces the account in other
tabs too.

### Different internal and external URLs

Internal users keep the console host name (for example `https://styrimp.corp.contoso.com`); remote users come in through the application proxy external URL (for example `https://styrimp-contoso.msappproxy.net`).

1. In **Settings > General**, set **External host name** to the external DNS
   name without a protocol or path. Check certificate coverage before saving.
   The page shows the external URL and redirect URIs. Use the internal
   console address while changing or removing an existing external name.

2. Publish an application proxy app:
   - Internal URL: `https://<console host name>/`
   - External URL: the external URL above
   - Pre-authentication: Microsoft Entra ID
   - **Translate URLs in headers: No.** The connector then routes to the internal URL but passes the external host name as the `Host` header, so the console builds sign-in redirects back to the external URL ([Microsoft guidance](https://learn.microsoft.com/entra/identity/app-proxy/conceptual-deployment-plan)).
   - Translate URLs in application body: No (the console uses relative links).
3. For each sign-in app, copy its HTTPS Web redirect URIs for both the console and external name from **Settings > App registrations**.
4. Use a certificate from your CA for the console host name so the connector can validate the backend.

Internal and remote sessions are separate: a user who switches between the two URLs signs in once on each.

### Identical internal and external URLs

Microsoft's preferred setup ([application proxy FAQ](https://learn.microsoft.com/entra/identity/app-proxy/application-proxy-faq)) uses one host name everywhere, in a domain verified in your Entra tenant: internal DNS points to the host, public DNS has a CNAME to the application proxy address (split-brain DNS), the app uses a custom domain with its PFX, and only one redirect URI per sign-in app is needed. Leave **External host name** empty.

### Optional customer host name

By default customers use the console address and staff use its `/msp` path.
To offer a separate customer address, open **Settings > General** as a partner
administrator. You can also set `STYRIMP_CUSTOMER_HOSTNAME` in the installer
answers file. Existing environment files need no changes.

1. Choose a full DNS name such as `customers.example.org`, different from the
   console and external names. Make it resolve from the installation and from
   customer devices. Both optional names use public HTTPS port 443. If Caddy
   uses a custom port, forward public 443 to that port and preserve the Host header.
2. Before adding the name, replace a PEM or PFX certificate in **Settings >
   Certificate** with one covering all names, including the new name. With
   internal TLS, Caddy issues a separate certificate automatically. The host
   checks the listener for each name and rolls back if verification fails.
3. Enter **Customer host name** without a scheme, port or path. Register the
   Web redirect URI ending in `/api/customer-auth/callback/customer` for this
   name on STYRIMP - Customer Portal. Keep the existing staff host registrations.
4. Save and apply the settings. The host checks that the new name resolves and that
   the certificate covers it and the console name before changing anything. Confirm the customer login page
   and organisation sign-in from a customer device. DNS resolution alone cannot verify
   proxy routing. Clear the field and apply again to remove this address.

Caddy uses the incoming Host to restrict the customer address. Staff pages,
administrative APIs and machine APIs return 404 there. Partner sessions are refused. Only Caddy should be exposed.
The internal and external administration names retain both portals so existing
bookmarks, customer callbacks and recovery access keep working. Cookies stay on
the name used to sign in. Adding the first customer address or removing it
switches the staff cookie names. Sign in again when prompted.
Restrict access to administration names separately
if they should be reachable only from a private network.

## Connection status

Open **Settings > Connection status** as a partner administrator. The list covers
all customers. Open a row for the reason, the next step and a link to the relevant
settings. For customer syncs, the list shows the latest success across the group.
The details name up to eight affected customers or webhook scopes. Times are in
Vienna time. **Refresh status** rereads saved results and checks the local HTTPS
listener. It does not contact providers, start jobs or send test messages.

**Needs attention** comes first. **Waiting** means work is pending or paused.
**Off** means the feature is disabled or no active customer uses it. **Not verified**
means there is no reliable result. If a source could not be read, refresh the list
and check that source on its own page. Microsoft invoices also show **Not verified**
when [the lines do not add up](PARTNER-INVOICES.md#when-the-lines-do-not-add-up) to
the listed amount, with the difference.

- Background jobs use the job server heartbeat. Inventory syncs go out of date
  after 6 hours for licenses and 48 hours for devices. The limit is 48 hours for
  Azure usage, Microsoft invoices and verified backups. An overdue sync still
  needs attention while a retry is pending. If scheduled syncs have stopped,
  check **General > Background jobs**.
- Open the customer to refresh a FLYTIMP report after a day or a temporary error.
  A rejected or expired credential needs attention.
- Request mail covers staff and customer messages. Check the mail setup and
  the latest batch in **Notifications**. The server must have accepted mail for
  every recipient attempted. Branding changes keep the delivery history valid.
  A change to delivery settings requires fresh evidence. A refused recipient
  address alone keeps mail **Working** while the server accepted another mail in
  the last 30 days. Check the recipient addresses in **Notifications**. If the
  server gives no clear reason (a plain 554), it counts as a general failure.
- A webhook receiver that returned HTTP 410 needs attention. A successful test
  can confirm a receiver without deliveries if it applies to the current settings.
  After you rotate the signing secret, send a new test. Earlier tests and
  deliveries do not confirm the new secret.
  Mail and webhook successes are current for 30 days.
- **Accounting** uses the latest **Check connection** result or successful invoice
  download since the last settings change. Linking or unlinking a customer number
  keeps that result. Run the check again if the last success was more than 30 days
  ago. Only administrators can see check results in Activity.
- **Certificate** checks the certificate served locally. Check the listener if
  it does not answer. Check the names and fingerprint if they do not match.
  Replacement warnings start 30 days before expiry for manually installed
  certificates. Caddy renews its internal certificates automatically.
- **App registrations** shows the expiry of each active secret. Warnings start
  30 days before expiry. A pending change shows **Waiting**, an unreadable
  credential needs attention and a missing date shows **Not verified**.
  Customer sign-in shows **Off** until configured.

## General settings and recovery

Fresh installs and manual upgrades install `styrimp-settings.path` and
`styrimp-settings.service` alongside the updater. For the first upgrade from
a release without these units, run the **new** release’s `deploy/update.sh`
during maintenance. An older installed updater uses its own installer scripts
and cannot register the new units. If it already installed the release, use
the current release's `deploy/update.sh --force` once. The existing settings
and defaults are retained.

In **Settings > General**, a partner administrator can change the external and customer
host names, device changes and background jobs. Check **Autopilot devices >
Operations** before saving. Finish device work and wait for maintenance to
end. Review the proposed changes, then select **Apply settings**. Keep the
page open while it reconnects. If you remove the name you are using, sign in
again at the internal address.

The API submits a restricted request through `update/inbox/settings.json`.
Only the host helper writes the environment file. It holds the installation and work
locks, checks for active work, records a private journal and atomically
replaces the environment file. Only Caddy needs to restart for a name change.
The API restarts for device or job changes. The host checks API and web
readiness, refreshes the certificate host names and publishes a durable
`update/settings-result.json`. Every result consumes the previous revision.

If the restart fails or power is lost before the result is durable, the
service restores the previous settings and checks readiness again. It runs
at boot. While recovery remains incomplete, new writes and jobs stay blocked.
Keep `.updater/settings-journal` and the exchange intact. Correct the cause,
then restart the service and watcher.

```bash
sudo systemctl status styrimp-settings.service styrimp-settings.path
sudo journalctl -u styrimp-settings.service -n 40
sudo systemctl reset-failed styrimp-settings.service styrimp-settings.path
sudo systemctl start styrimp-settings.service styrimp-settings.path
```

For SSH recovery of application proxy access, use
`sudo "$ROOT/current/deploy/external-host.sh" access.example.test`
or replace the name with `--clear`.

## Operations

> [!WARNING]
> **Version 0.4.2 and earlier can lose all data during a restore.** Their `restore.sh` deletes the current
> database before it knows that the backup is complete. Copy the backup you want to restore out of the
> `backups` folder, because an update removes the oldest ones. Then update and restore. If you cannot update,
> follow [Restore with 0.4.2 and earlier](#restore-with-042-and-earlier) before you start.

**On a new server, install the newest version first.** Put the saved access record in place
before you restore the database. Restoring to an older version and then upgrading can look
like an ordinary update and let customers back in without a check.

New backups use `styrimp-` in both layouts. The inventory, collision checks,
retention and restore accept both prefixes. In each restore example, replace
the timestamp with the actual UTC timestamp and use `prefix=skye` for older
archives. Keep all files from the same run together.

```bash
cd "$ROOT/current/deploy"
sudo ./backup.sh                                  # database, files and configuration into $ROOT/backups
# Choose the matched backup timestamp and prefix before restoring
stamp=20260101-030000
prefix=styrimp
sudo ./restore.sh "$ROOT/backups/$prefix-db-$stamp.dump" "$ROOT/backups/$prefix-storage-$stamp.tar.gz"
sudo bash -c '. ./lib.sh; compose ps'
sudo bash -c '. ./lib.sh; compose logs -f api'
```

### Restore safely

The restore shows progress and keeps redacted migration and readiness output in
`$ROOT/.updater/restore-private.log` (root only). If a check fails, the script shows
the private output and its path. Keep it private.

Startup and migration stop if the database contains a migration unknown to this release.
Install the release that created the backup or a newer release and retry the restore.
Keep the migration history intact. An April 2026 installation can have two entries for
the first migration. Keep both. The earlier entry is accepted only alongside the final one.
Older releases may lack this check.

**Restoring into 0.4.21 or later** works even if the backup predates the staff check.
Use `restore.sh` from the installed release. Older scripts cannot request a staged
migration safely and the command stops before replacing the database. The restored
database can restart with the same MSP app, activation and tenant, even after an update rolls
back and the confirmation expires. After an automatic return or SSH recovery, an installation
that already enforces staff membership can restart in the same directory if no migration
is pending. The customer portal also stays available if the MSP app file cannot be read.
Staff still need a valid member token from the active app. The first confirmed administrator
sign-in records the new activation. This restart allowance never confirms an update. If the backup lacks a matching cutover
record, [confirm staff membership](#before-updating-to-0421-or-later) before the next update.
Staff need the `acct` access token claim even on the first sign-in after restore.

Restoring an older backup loses renewal requests and decisions recorded after that backup.
It can also reopen requests that staff have already scheduled. Microsoft keeps its own
schedule. Before processing Orders, sync licenses and compare the customer, subscription,
renewal date and target seats or cancellation with Partner Center and your request records.
Re-enter missing requests that still apply. If the change is already scheduled, record
that in Orders without scheduling it again. Review overdue or changed terms individually.

Use the newest version for every restore. A restore replaces the current data for good.
If you may need it again, run `backup.sh` first. Keep the newest `styrimp-access-<time>.json`
and its checksums in restricted storage away from the server, even when restoring an older dump.

On a **new, empty installation**, run the following command before `restore.sh` if you have a
saved record. Partner staff may already have signed in, but add no customer first. On the original
server, leave the live record in its separate volume.

```bash
sudo "$ROOT/current/deploy/access.sh" use-record /path/to/styrimp-access-20260101-030000.json
```

Customer sign-in, existing sessions and customer mail pause during the review. Staff can
still sign in. STYRIMP keeps the stricter restrictions from the database and the access
record. A missing customer returns suspended. Review the tenant IDs, people, roles
and modules before opening access. Former guests cannot sign in as guests, even
after a pause is lifted. They need organisation sign-in and an approved role.
Check any differences in object IDs and home tenants against your records.

Every pause removes **May request changes** from everybody. Give it again after opening access.
An older version cannot read an access record containing a **May request changes** grant
and pauses customer access. Before going back, remove every such grant, including grants
on suspended identities, and close every pending or approved change request. The database
downgrade refuses to proceed until both conditions are met. Preserve a backup first because
downgrading drops closed change request history.

Sign in as a partner administrator and open **Settings → Customer sign-in → Access recovery**.
If prompted, check the record first. Compare each customer with your current records,
including organisation sign-in and role assignments. Resolve differences, then confirm each review. Lift
one pause at a time or mark every customer reviewed and choose **Lift all pauses**
when available. Refresh and review again if access changes. If a record write fails,
check free space and permissions on the server and retry. Customers remain paused
until the record is written.

If the console is unavailable, use the server commands instead.

```bash
cd "$ROOT/current/deploy"
sudo ./access.sh status
sudo ./access.sh open --all
```

Opening all customers requires an applied record and no unmatched entries. If the record
was lost or damaged, use `use-record` with the newest trusted copy, then check again.
Without one, check each customer against your own records. `status` also applies a record that
it finds, so read its list again after each step. Until the last customer is opened, no unknown
customer can sign in for the first time. The backup cannot tell you
who lost access later. Resolve differences before confirming each tenant separately with
`sudo ./access.sh open --customer <tenant-id>`. Opening asks for confirmation. Scripts
can add `--yes`. Opening lifts the pause and leaves suspensions and revocations in place.

The first update to a version with this check starts the record. If the backup inside that update
takes more than six hours, customers are paused as after a restore. Check and open them the same way.

After restoring a **whole-machine snapshot**, keep the server isolated and run
`sudo ./access.sh pause` before reconnecting it. A snapshot can roll back the database
and the live record together. STYRIMP cannot detect this. Check later access changes against
a newer copy or your own records. A database loss just after a change can also lose
that decision if the record had not yet been written. The same applies as long as a full disk prevents
writing, so free the space soon. Customers stay out until then. `restore.sh` always pauses access, a
database put back by hand from that time may not.

`restore.sh` works on a second copy and replaces the current data last:

| Step | STYRIMP is | If it fails |
| --- | --- | --- |
| Compare checksums, read every archive to the end, check the free disk space | running | Nothing was changed |
| Restore the database, files and credentials next to the current ones, bring the copy to the installed version and read the credentials with the current key | running | The copy is removed |
| Replace the current data and start STYRIMP with the restored data. It is not reachable yet, background jobs and device changes are off | stopped | The previous data returns by itself |
| STYRIMP answers | running again | The previous data has been removed |

The second copy needs free disk space for the database and the uploaded files. The script estimates it
first. If the space runs out later, the current data stays in use. After a power cut or a lost server
connection, finish or undo the restore with one command. Other maintenance waits for it.

```bash
sudo "$ROOT/current/deploy/restore.sh" --recover
```

If the console update itself was interrupted while it went back to its backup, the update service
finishes the restore. By hand, use `update.sh --resume` instead of the command above.

`backup.sh` writes `styrimp-checksums-<time>.sha256` next to each set. Keep the file with the archives
when you copy them. It finds every changed byte, but it does not protect against a person who can
change both.

**Backups of version 0.4.2 and earlier have no checksums.** Cut-off files are still found, a changed
byte may not be. `restore.sh` therefore first copies the current data to
`backups/before-restore-<time>` and names the folder at the end. Restore from it in the same way if
something is wrong. Retention never removes these folders. Delete them yourself when STYRIMP works as
expected, they contain customer data. If the database is already gone,
the copy holds only the uploaded files and credentials. If the current data cannot be copied at all, add
`--without-copy`.

If `restore.sh` reports **Data of another restore is still present** and there is no interrupted
restore, it found a database or `.restore-` entries that it did not create. It never removes them. Find
out what they contain, move them away and start again.

#### Restore with 0.4.2 and earlier

These versions delete the current database before they know that the backup is complete.
A damaged backup then leaves STYRIMP without data. Update before you restore. If you cannot update,
first put the set you want to restore where retention cannot remove it, because `backup.sh` deletes
old sets. Then back up the current data, copy that set as well, and read every archive to the end:

```bash
cd "$ROOT/current/deploy"
keep="$ROOT/keep-$stamp"
sudo install -d -m 0700 "$keep"
sudo bash -c 'cp -a "$1"/backups/*-"$2".* "$3"/' bash "$ROOT" "$stamp" "$keep"
sudo ./backup.sh
now=20260102-030000   # the time backup.sh printed
sudo bash -c 'cp -a "$1"/backups/*-"$2".* "$3"/' bash "$ROOT" "$now" "$keep"
sudo bash -c '. ./lib.sh; set -e
  for time in "$2" "$3"; do ls "$1"/*-db-"$time".dump "$1"/*-storage-"$time".tar.gz "$1"/*-env-"$time".env "$1"/*-client-secrets-"$time".tar.gz; done
  for file in "$1"/*.dump; do compose exec -T postgres pg_restore --file=/dev/null < "$file"; done
  for file in "$1"/*.tar.gz; do tar -tzf "$file" > /dev/null; done
  echo "Every archive can be read."' bash "$keep" "$stamp" "$now"
```

Continue only after **Every archive can be read.** and restore from the files in `$keep`.
A set from before STYRIMP stored client secrets has no `client-secrets` archive. Leave that name out then. This finds a
cut-off file, but it does not prove that the restore will succeed. Keep the folder until STYRIMP works
with the restored data.

If a restore with one of these versions already failed, do not start it again with the same file. Leave the
backups in place and restore the newest set that passes the check. Uploaded files are replaced only after
the database, so they are usually still complete.

### Backups

**Daily backups start off**, including on existing installations. As
**Partner.Admin**, open **Settings > Backups**. Set the daily time in Vienna,
choose 1–90 verified sets to keep (default 14), enable the schedule and save.
**Back up now** works with the schedule off. Remove any older cron schedule
before enabling this one to avoid duplicate runs. The page shows free space,
the last result and up to 200 recent sets. Restore remains a host operation
using the command above. See also **Back up and restore encrypted credentials**.

The installer and upgrades add `styrimp-settings.timer` to the settings
service and watcher. The committed release’s settings initialization installs
the timer on the first console upgrade as well. The timer checks the Vienna
clock every minute, including after a restart. A skipped spring time runs at
the first available minute after the gap. A repeated autumn time runs once.
A missed time can catch up on the same day. Changing to an earlier time after
it has passed schedules the first run for tomorrow.

The root helper uses the shared maintenance lock and `backup.sh`. Wait for
an update, certificate or settings change to finish. Console and scheduled
runs need at least 1 GiB free, or twice the latest verified size plus 512 MiB
if larger. Allow extra space for growth. The script reads both tar archives,
checks the database dump with `pg_restore` without connecting to a database,
and compares the configuration copy. Verification does not test a full restore.

Retention runs only after successful verification, across scheduled, manual
and update backups. It preserves the newest verified set. Unverified, incomplete,
changed or unrecognised sets lack a matching verification record and stay
untouched. The backup script of releases without **Settings > Backups** removes
the oldest files after 14 sets without this check. For the first upgrade from
such a release, run `deploy/update.sh` from the extracted new release instead
of the console, or first copy a good set out of `backups/`. Check these separately before removing anything. An explicit
`STYRIMP_BACKUP_KEEP` still overrides the count for a host invocation.

Keep the root-only `.updater/backup-journal` and verification records in place.
On restart the settings service reports an interrupted run or confirms a
completed set. It never repeats an uncertain backup. The host retains the
latest 200 scheduled results for the API to audit after downtime, independently
of archive retention. Check free space and the host service, then use
**Back up now** if needed.

## Platform updates

### Before updating to 0.4.21 or later

Guest sign-in ends in 0.4.21. Customers who relied on it lose access until they
sign in through their organisation and receive a role. People already approved
with their organisation account keep it. [Move the others off guest accounts](GUEST-ISOLATION.md#before-updating-on-0419-or-0420)
and set up the Customer Portal app before the maintenance window.

1. **On 0.4.18 or earlier, install [0.4.20](https://github.com/Rismondo-NET/STYRIMP/releases/tag/v0.4.20) first.**
   In **Settings > Platform updates**, check for updates, install 0.4.20 and
   reload the console. Older helpers offer the last `.tar.gz` release.
   If you already run **0.4.19 or 0.4.20**, go straight to step 2.
2. In the **STYRIMP - MSP** app registration, choose **Token configuration >
   Add optional claim > Access**, select `acct` and choose **Add**. Sign out
   and sign in again at `/msp/login` as a **Partner.Admin** who is a member of the
   partner directory. A guest cannot complete this check.
3. In **Settings > App registrations**, check the confirmation date under
   **Staff check**. Check for updates again and install the new version within
   seven days. Changing the MSP app ID or tenant requires a new confirmation.

Both update methods check before building and again just before downtime.
If the check fails, the installed version keeps running. This also applies to an
existing installation with no staff records. The manual update reports sign-in
counts when available. Check the database connection and server clock if the
confirmation is unreadable, expired or dated in the future.

Verify that `AZURE_AD_TENANT_ID` and `PARTNER_CENTER_TENANT_ID` identify the same
partner directory. If you changed the installation settings, follow
[Change the MSP app on the installed version](APP-MSP.md#change-the-msp-app-on-the-installed-version)
before signing in again. The installed services still use the old settings until
you run `compose up -d --no-deps web api` as shown there. Repeat steps 2 and 3.

The migration check allows one extra day for the backup after shutdown. This
does not extend the seven-day window for starting an update. Once the switch is
complete, later updates can use the recorded switch for the same app, activation and tenant.
After an SSH change or automatic return, sign in again as a member with **Partner.Admin** before updating, even when returning to the original client ID.

If the console cannot offer 0.4.20, download **styrimp-0.4.20.tar.gz** and
**styrimp-0.4.20.tar.gz.sha256** from the
[0.4.20 release](https://github.com/Rismondo-NET/STYRIMP/releases/tag/v0.4.20).
In a new directory containing both files, run the following, then continue at step 2.

```bash
sha256sum -c styrimp-0.4.20.tar.gz.sha256 &&
  tar -xzf styrimp-0.4.20.tar.gz &&
  cd styrimp-0.4.20 &&
  sudo ./deploy/update.sh
```

### Configure the release source

Existing installations first need a manual upgrade to a release containing the updater.
The installer and successful upgrades install a stable root-owned helper and systemd
units. Console updates require Python 3.9 or later and systemd on the Docker host.
New installations check both prerequisites before making changes. No container needs the
Docker socket, host privileges or GitHub credentials.

The default repository (`Rismondo-NET/STYRIMP`) is public. Keep the default
`UPDATE_REPOSITORY` and leave `UPDATE_GITHUB_TOKEN` blank in the installer or
restricted answers file. Checks and downloads work without a GitHub account.
If an older helper asks you to connect GitHub, [update manually](#update-manually)
once. The new helper enables anonymous access and keeps your daily check setting.

Treat publishing access to the release repository as root access to the installation.
Checksums protect the download but do not establish an independent publisher identity.
Only the host administrator can change the repository. To use a trusted fork,
run the following over SSH with its owner and repository name. The first command
reads a hidden prompt or a single line from standard input. Press Enter for a public
repository. Omit the repository to keep the current one. Changing the repository
or token over SSH discards a prepared download.

```bash
cd "$ROOT/current/deploy"
sudo ./update-source.sh set OWNER/REPOSITORY
sudo ./update-source.sh test
```

To remove only the token later and return to anonymous access:

```bash
cd "$ROOT/current/deploy"
sudo ./update-source.sh remove
```

For a private fork, create a fine-grained GitHub personal access token for **only**
that repository with **Contents: read** and no write permissions. Set an expiry
date and replace it before expiry. As **Partner.Admin**, open **Settings > Platform
updates** and choose **Use a private repository** to add the token. You can also
replace or remove a saved token here. STYRIMP checks a new token before saving it.
Install or discard any prepared release first. Removing the token keeps the same
repository, so a private fork will need a new token before checks can succeed.

The repository and token live only in the host's root-readable environment file
and its restricted backups. Use the Compose wrapper shown above to exclude them
from Compose interpolation. Never source the file, pass the token as an argument
or include it in support logs. Keep answers files outside release directories
and remove them after installation.

Allow outbound HTTPS to `api.github.com`, `release-assets.githubusercontent.com`
and `objects.githubusercontent.com`. Only the API host receives authorization.
In **Settings > Platform updates**, turn **Daily update checks** on or off.
The page shows the last successful and next scheduled checks in Vienna time.
The host checks at boot when enabled and daily at 03:00 UTC, subject to
provider delays. It never installs releases on a timer. Existing disabled
timers stay disabled on upgrade. Manual checks remain available.

### From 0.4.19 to 0.4.20

The console of 0.4.19 asks for the staff check before it installs 0.4.20. If the
check is missing, the update stops and the installed version keeps running.
Once 0.4.21 is published, the console of 0.4.19 offers 0.4.21 directly, which
[ends guest sign-in](#before-updating-to-0421-or-later). To install 0.4.20 instead,
update manually. Otherwise choose one of these:

- **Confirm staff, then update in the console.** In the **STYRIMP - MSP** app
  registration, choose **Token configuration > Add optional claim > Access**,
  select `acct` and choose **Add**. Sign out and sign in again as a
  **Partner.Admin** who is a member of the partner directory. **Settings > App
  registrations** then shows the date under **Staff check**. Update within seven
  days. The version after 0.4.20 needs this claim too.
- **[Update manually](#update-manually).** The script in 0.4.20 does not ask for the check.

From 0.4.18 or earlier, the console installs 0.4.20 without the check. Guest
sign-in keeps working in 0.4.20.

### Update from the console

1. Sign in as **Partner.Admin** and open **Settings > Platform updates**. Select
   **Check for updates**. A newer release also appears on the partner Overview.
2. Review the release notes. The archive checksum does not cover them. If the
   notes are shortened, follow the link to the full release on GitHub.
   Choose **Download and check**. The host
   checks the GitHub asset size, SHA-256 digest and matching published checksum.
   It inspects the archive in private staging. The release must be a non-draft,
   stable `vX.Y.Z` with exactly `styrimp-X.Y.Z.tar.gz` or `styrimp-X.Y.Z.tgz` and its `.sha256` file.
   The stable `0.2.0` follows `0.2.0-dev.abc1234`. Older versions are never offered.
3. Choose **Discard release** to abandon the prepared package, or **Install update**
   and **Confirm installation** during a maintenance window. Ask users to save
   work first. Both portals are interrupted for the backup, migration and restart.
   The first bar counts completed steps. The second shows the current step.
   Only the archive download can show a percentage, when the host reports bytes.
   Leave the page open. It shows the last confirmed step and reconnects automatically.
   After success, choose **Reload console** to load the new version. The host keeps
   the installed version’s notes across checks. Older hosts may omit these notes.
   If installation stops, check the failed step and whether the previous version
   was restored. For **Recovery required**, ask the host administrator to resume
   the update before trying again.
4. If work is still in progress, let the jobs and device batches finish before
   trying again. An unresolved submission must be reconciled before upgrading.
   A prepared release pauses automatic checks until installed or discarded.

### Update manually

The update script refuses older versions, even with `--force`. A stable release
can replace a development build of the same version.

Extract the new release on the host and use its update script. On the first
upgrade from a release without the work lock, pause users and confirm no device
operations are active before starting. Keep the extracted directory until success.

```bash
sha256sum -c styrimp-X.Y.Z.tgz.sha256 &&
  tar -xzf styrimp-X.Y.Z.tgz &&
  cd styrimp-X.Y.Z &&
  sudo ./deploy/update.sh
```

For 0.4.20 and earlier, use `.tar.gz` in place of `.tgz`.

`sudo "$ROOT/current/deploy/update.sh" --force` rebuilds and restarts the
installed version. It needs internet access for a local build and cannot be
combined with `--images`. Development releases such as `0.2.0-dev.abc1234` are supported
for manual installs. Both update paths use the same transaction and retain the
existing device-write, job and backup retention settings. Allow enough space for
both sets of images, staging and the backup.

A console update run by the installed 0.2.0 helper still uses `skye-api` and
`skye-web` tags. The next update run by the new helper uses `styrimp-api`
and `styrimp-web`. The database and named volumes stay with the same project.

The host builds trial images or verifies and loads the supplied bundle while
the current platform runs. Both paths stage Caddy and PostgreSQL before
downtime. PostgreSQL keeps running its existing image until the next planned
container recreation, such as a full Compose down and up. The new release
uses PostgreSQL 18 on Debian trixie and keeps the existing data volume.
The 0.1.1 console updater does not stage the new PostgreSQL image. After a
console upgrade from 0.1.1, run this while online before disconnecting or
recreating containers. It downloads missing images without restarting services.

```bash
sudo bash -ec '. "$1/deploy/lib.sh"; ensure_runtime_images "$1"' bash "$ROOT/current"
```

Manual restore checks both images before stopping services. If either is
missing and the registry is unreachable, reconnect or load the bundle of the
installed version from its extracted release, then retry.

```bash
sudo python3 -I ./deploy/images.py load /root/styrimp-images-0.2.0-amd64.tar.gz --version 0.2.0
```

The host then blocks new
mutations and jobs, checks unfinished work, stops Caddy, web and API, and runs
`backup.sh`. The current release link, image tags and version stay unchanged during
the trial. PostgreSQL stays up. The candidate runs migrations and starts privately
with jobs and device writes disabled. A temporary Caddy command with no published
ports checks API readiness and the login page. Only a successful trial permits
the durable **commit** step. The host then activates the new images, link and
version, starts normal services, verifies readiness and refreshes the helper.

After a successful update the host keeps the running version and the one before
it. It removes the release folders and images of older versions and build cache
that was not used for 24 hours. Backups and data volumes are never touched.

### Recover an interrupted update

A failure at **migrate** happens after services stop and the backup finishes.
The candidate checks staff membership again as a fallback before applying migrations.
If that check fails, the updater restores the backup and restarts the previous
version. A rollback to 0.4.19 or 0.4.20 restores guest sign-in under the previous settings,
including the stored **New guests** choice. Verify access, repeat the staff check
and retry. Do not use a downgrade to recover after commit.

The service resumes on boot even with the daily timer disabled. To inspect an
interruption, use the commands below. The private journal contains the current
phase. Its absence means no installation transaction is active.

```bash
sudo systemctl status styrimp-updater.service styrimp-updater.path
sudo journalctl -u styrimp-updater.service -n 40
sudo cat "$ROOT/.updater/journal"
sudo cat "$ROOT/.updater/operation/stamp"
```

* Before `commit`, a failed trial stops the candidate, verifies the recorded dump
  and restores the database if migrations could have started. It starts and checks
  the previous release. Uploaded files and credentials were never changed by the
  trial. A failed build or busy platform leaves the running version alone. The trial
  runs without background jobs, so a rollback leaves the previous release no job
  that only the newer one has, such as the hourly end-of-term read.
* At `commit`, `start`, `refresh` or `complete`, continue forward. **Never restore a
  pre-update database automatically after this point.** Normal traffic or workers
  may have made changes. The same applies once rollback reached `restart`, when
  the old database has already been restored or required no restore.
* Correct the reported problem first, such as a stopped Docker daemon or a full
  filesystem. Leave the journal, release directories and matching backup intact.
  Resume a console update with the following commands.

```bash
sudo systemctl reset-failed styrimp-updater.service
sudo systemctl start styrimp-updater.service
sudo systemctl start styrimp-updater.path
```

For manual recovery without systemd use `sudo ./deploy/update.sh --resume` from
the extracted release. It uses the transaction's saved scripts and decides the
direction from the journal. A nonzero exit after a verified rollback means the
requested update failed. For a damaged backup or persistent readiness failure,
keep traffic stopped and investigate before repeating recovery. Do not remove
the journal to force a fresh update. An intentional disaster restore discards
later data and needs a separately verified backup and operator decision.

## Customer request email

With **Staff notifications** on, the same recipients receive reminders for open renewal
requests from customers and staff. The hourly check uses Vienna time. It sends a reminder
seven days before renewal (or at creation if later), on the last term day, on renewal day
and once when review is needed. Only the current stage is queued. A closed request,
removed recipient, changed stage or disabled staff notifications stop a queued reminder.
Customer decision mail follows the separate **Customer emails** switch.

Notifications start off. Existing installations need no new environment variables.
Allow the API to reach the intended mail server and keep background jobs enabled.
The installer already sets `STYRIMP_PUBLIC_URL` to the console HTTPS origin, including
any custom port. Partner links use the external HTTPS host when configured
and fall back to the console address. Customer decisions link to the customer
host when configured, otherwise to the same host as partner links.

1. As a partner administrator open **Settings > Notifications**. Enter the SMTP
   host, port (default 587), security and sender address. STARTTLS verifies the
   server certificate. Use **None** only for an anonymous relay on a trusted network
   where sending customer information unencrypted is acceptable.
2. For sign-in use STARTTLS, enter the username and set the password. The password
   is write-only. Changing host, port, security or username requires re-entry.
   To switch to anonymous delivery, remove the password and save first, then
   clear the username. To change the password use **Replace password**.
3. Add up to 20 recipients trusted to receive requests from **every customer**,
   including requester names and notes. Save settings, then select **Send test
   message**. Tests use saved recipients even while automatic notifications are off.
   Check **Last test message** and the inbox before turning notifications on.
4. Turn on **Staff notifications** and save. License and Azure requests from
   customers queue mail in the same transaction. Staff requests do not.
5. Turn on **Customer emails** separately to email the requester when a partner
   approves, rejects or marks a request complete. The message includes the
   decision note and a link to the request. Write notes for the customer.
   Approval alone does not place an order. Withdrawal and deletion send no update.
   **Recent customer deliveries** shows status and time without mailbox details.
6. In **Email branding**, select a logo, enter a name, choose a header colour
   and add optional footer text. Check the live preview, then save. **Reset to
   default** restores STYRIMP branding when saved. Branding applies to all emails.
7. Under **License reminders**, choose **Term ends and renewals**, **Return
   windows** or both. Both start off and require **Staff notifications**.
   Choose the first reminder 8 to 60 days before term end (default 30).
   Under **Email branding > Sample email**, choose **License reminders** to
   preview a fictional summary. Save settings. See [when reminders arrive and
   how to dismiss them](GETTING-STARTED.md#license-reminders).

**Staff notifications** and **Customer emails** start off and work independently.
Changing either switch or a recipient affects future requests. Queued request
messages retain their original recipients. Delivery stops if the recipient no longer has an approved organisation account or if a continued guest record has changed address. Customer
updates require a valid `email` claim from Microsoft Entra at sign-in. Existing
users need to sign in again after the upgrade. Check **Users** on the customer
page for missing addresses. A missing address never blocks the request decision.
The sign-in name is never a fallback mailbox.

The browser converts PNG, JPEG, WebP or SVG logos into a PNG up to 1200 × 400
pixels and 256 KiB. Mail displays the embedded logo within 180 × 40 pixels.
Each message includes HTML and plain text and needs no external images.

The worker checks for due messages every minute. A sent result means that the
mail server accepted the message. Temporary refusals retry after one and five
minutes. If acceptance is uncertain, check the inbox or relay logs. The worker
does not repeat an uncertain delivery. Disabled background jobs pause delivery.

Keep the matching `CLIENT_SECRETS_ENCRYPTION_KEY` with restricted backups.
The database backup contains the encrypted SMTP password. If the key is missing
or the password cannot be decrypted, delivery stops. Restore the original key
or replace the password in Notifications once the key is configured. The SSH
client secret recovery commands affect only the application overrides.

## Changes at Microsoft

Device changes are off by default. Check the existing settings before updating an installation that already registers devices.

- **Autopilot devices:** registration, removal, moves and deployment profile assignment are off unless the environment file contains `DEVICES_PROVIDER_WRITES_ENABLED='true'`. An installation from before this setting existed is also off after the update. Enable **Device changes** in **Settings > General** only when the console may change real customers’ devices.
- **Inventory freshness:** devices sync on the hour and licenses at minute 30 UTC. Both skip successful reads less than 30 minutes old. **Keep up to date automatically** also checks inventory on page open and focus, even when scheduled jobs are paused. The minimum age is five minutes for licenses and 15 minutes for devices. Turn this setting off per customer to allow only manual syncs.
- **Background jobs:** turning off **Background jobs** in **Settings > General** sets `BACKGROUND_JOBS_ENABLED='false'` and pauses scheduled sync, file validation, upload result checks, moves and notification delivery. It maps to `Hangfire:ServerEnabled`. The default is `true`. Uploads accepted without a worker stay submitted. Check them in Partner Center.
- **Licenses:** requests are recorded and never sent. The environment file cannot change that.

### Autopilot move recovery

**An update enables background moves wherever both device writes and background jobs are already on.**
Renaming stays disabled. Require the independent release review and verify the integration with a test
device before using moves for customers. A move removes the device before registering it again.
Microsoft can refuse re-registration, especially when only serial number, manufacturer and model are available.
The assigned user and group tag set in Intune can be lost.

- Check **Autopilot devices → Operations** before maintenance. Let moves and tracked uploads finish before disabling jobs or
  writes, rolling back a release, restoring backups or migrating hosts. Closing the browser does not cancel a move.
- PostgreSQL stores the current step, the original profile and registration data. The storage volume holds a
  verified initial recovery file at `moves/<customer UUID>/<operation UUID>/registration.json`. Protect both
  backups like uploaded device files. Do not copy hashes, keys or provider responses into support tickets.
- A restart resumes queued work at the recorded step. Every 10 minutes the job server requeues moves and
  automatically tracked uploads that are due and have made no progress for 15 minutes. A duplicate worker
  checks the same locked journal. Uploads accepted for manual checking stay submitted.
- A lost write response is reconciled by reading Microsoft. A 429 or failed sign-in before dispatch
  allows a retry after the requested delay and fresh inventory checks, up to 40 attempts per device
  and step. Check the result in Operations if the worker exhausts those attempts.
- A move requires an existing destination and at least one device left in each source group. A rejected
  registration or missing destination after removal triggers an attempt to return the device to its
  original group. New moves cannot recreate a missing group. When upgrading, an older move that
  already removed a device can make one attempt to create its requested new destination if both
  groups are gone, or recreate a missing source during return. Check Operations before intervening.
  Separate removals from either group are blocked during a move. Only a confirmed move allows work on
  the next device. Even a successful restoration stops the operation and leaves later devices unchanged.
  Review the refused device and start a new move without it.
- Disabling background jobs pauses queued work until the server runs again. Turning off writes stops further
  provider changes, **including automatic recovery after a delete**. When the worker sees the switch off,
  it closes the affected move and skips the remaining rows. Turning writes back on does not replay a closed move.
- If a device disappears while waiting for removal, including after a 429, the move stops without
  registering it automatically. For a missing device, failed return or unconfirmed outcome,
  check all groups, pending requests and the deployment
  profile in Partner Center. Wait for any outstanding Microsoft job to finish and check again.
  If the device is still absent, an authorized administrator
  must re-register it using the saved identity, recreate the original group if needed, restore the saved profile,
  and verify the assigned user and group tag in Intune. Do not replay a stale database backup against live devices.

## Moving to another host

1. On the old host: `sudo "$ROOT/current/deploy/backup.sh"`.
2. Copy the matched database, storage, client-secret archive and environment
   backup securely to the new guest. Keep the environment copy root-only.
3. Install the same release with the original `CLIENT_SECRETS_ENCRYPTION_KEY`.
   Follow [Back up and restore encrypted credentials](#back-up-and-restore-encrypted-credentials)
   and supply the matching archive with `--client-secrets`.
4. Verify readiness and access on the new guest before switching DNS.

## Health

`/health/ready` on the API reports whether PostgreSQL and file storage are available. It is reachable only inside the Docker network; the scripts query it through the Caddy container.

## Admin client secret replacement

Partner administrators use **Settings > App registrations** to manage the three registrations independently. Customer administrators and device
operators cannot access the page or API. Create the replacement in the matching
Entra app registration, copy its value and actual expiry date, then save it in STYRIMP.
Keep the old secret until you have verified access with the replacement. Then delete the old secret in Entra.
The portal validates token acquisition before activation and audits replacements.
It never creates or revokes Entra credentials.

Enter dates as DD.MM.YYYY. The console records the end of that day in Vienna.
For a saved secret, **Correct expiry date** changes the reminder without asking
for the secret again or changing Entra. **Use installation secret** (**Use installation values** for STYRIMP - Customer Portal) checks that
the original credential can authenticate before deleting the saved override.
If validation fails the saved secret stays active. Both actions are audited.

The console warns partner administrators from 30 days before the recorded expiry
and after expiry. After signing in, choose **Record expiry date** in
**Settings > App registrations**. Use `--advanced` to enter dates during setup.
In an answers file, use these optional fields with DD.MM.YYYY dates.
Older installations can omit all three.

| App | Optional expiry setting |
| --- | --- |
| STYRIMP - MSP | `AZURE_AD_CLIENT_SECRET_EXPIRY` |
| STYRIMP - Partner Center | `PARTNER_CENTER_CLIENT_SECRET_EXPIRY` |
| STYRIMP - Customer Portal | `CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY` |

Skip a date to record it later. Setup rejects invalid dates. The API treats invalid or missing
dates as unknown and sends no expiry warning. **Record expiry date** updates only the reminder.
The encrypted backup includes these dates. A console date takes precedence while the same
installation secret is in use, including after switching back. If you edit a secret in `styrimp.env` by hand,
update its corresponding `_EXPIRY` line at the same time. Clear that line if the new
date is unknown. STYRIMP uses this setting when the saved date belongs to a different secret. Older releases can discard reminders when rewriting credentials.

**Check secret** contacts Microsoft and is audited. The result lasts until the API restarts
or the active credential changes. A token alone cannot confirm permissions. Check the
separate sign-in, inventory and Azure cost times for actual use.

Sign-in, token refresh, Graph and Partner Center read the current revision without
a container restart.

The encrypted volume is separate from customer uploads. API mounts `client_secrets`
read/write at `/var/lib/styrimp/client-secrets`; web mounts it read-only.
Compose fixes `CLIENT_SECRETS_ROOT` to that path. For development, enable both
`CLIENT_SECRETS_ROOT` and `CLIENT_SECRETS_ENCRYPTION_KEY` in `.env`;
the example shows these optional settings.

The installer prompts for an independent `CLIENT_SECRETS_ENCRYPTION_KEY`, or
generates it when left blank. Unattended installation generates it when omitted.
It must be base64 encoding of exactly 32 random bytes (`openssl rand -base64 32`).
The first upgrade generates it for older installations; later updates retain it.
It is written only to the root-readable environment file. Existing ciphertext requires this
key; keep it with restricted backups. The SMTP password also uses this key, with
a separate encryption purpose. Other credentials remain environment-only.

### Whole-app replacements

For [staff sign-in](APP-MSP.md#replace-the-staff-app), STYRIMP uses a separate encrypted `msp-app.json` and pending journal in the same backed-up volume. A damaged MSP file blocks staff access. Customer sign-in remains independent. Restore checks the backup with the configured encryption key and reports the staff client ID. Restoring encrypted credentials ends outstanding trials and discards saved trial proofs. Restoring an unconfirmed switch returns to the previous pair. Updates wait for confirmation or automatic return.

If the first preparation was interrupted and only a damaged `msp-app.pending.json` exists, with no `msp-app.json`, the original staff app stays active but updates remain blocked. Waiting will not clear the journal. Verify that the original app and secret still work, then [connect over SSH](#recover-over-ssh-when-sign-in-is-unavailable) and run the following command. Sign in again as a **Partner.Admin** member before retrying the update.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear-app AZURE_AD_CLIENT_SECRET --reason "Clear interrupted first preparation"
```

**Rolling back to 0.4.19 or 0.4.20** keeps the Partner Center and Customer Portal replacements readable but ignores the MSP replacement. Verify the original staff registration and its active original secret before rolling back. After Finish, if you deleted that registration, restore a working original app or configure the correct ID and matching credential in the installation first. Check for an original saved secret override.

Follow [Replace an app](APP-REGISTRATION.md#replace-an-app) for Partner Center or Customer Portal. The API publishes the client ID and secret together in encrypted `app-replacements.json` in the same backed-up volume. The original environment, `client-secrets.json` and `customer-app.json` stay in place. Earlier releases ignore the new file and use those original credentials. Verify them before rolling back software. Do not mix releases during a change.

Secret checks, replacements and expiry corrections target the current app, including after finishing. Use the app recovery actions below instead of the installation secret for a different client ID. An unreadable shared replacement file disables Partner Center and Customer Portal. If only its pending journal is damaged, STYRIMP audits and discards the journal when it can read the saved file. An active replacement and its saved way back remain usable if the original file is damaged. Restore the original file before clearing a replacement. Staff sign-in remains available if its own credentials are readable.

### Recover over SSH when sign-in is unavailable

Connect to the installation host with an interactive terminal and set `ROOT` as shown under Start here. Pass it as `STYRIMP_INSTALL_ROOT` as below. Without it the script uses the standard installation folder.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" replace AZURE_AD_CLIENT_SECRET \
  --expires-at 2030-01-31T23:59:59Z --reason "Restore administrator sign-in"
```

Use the actual Entra expiry instead of the example. The script silently asks for
the replacement twice; keep its value out of arguments, shell history and the
recovery reason. Replace `PARTNER_CENTER_CLIENT_SECRET` the same way.
The API web server need not run; Docker, PostgreSQL and the encrypted volume must
be available. Validation and auditing are required before activation.

For whole-app recovery set `KEY=AZURE_AD_CLIENT_SECRET`, `KEY=PARTNER_CENTER_CLIENT_SECRET` or `KEY=CUSTOMER_PORTAL_CLIENT_SECRET`. Use `review` to see the impact, then `back` to check and restore the exact previous pair while it is still retained.

```bash
KEY=PARTNER_CENTER_CLIENT_SECRET
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" review "$KEY" --reason "Review recovery"
REVISION='<revision from review>'
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" back "$KEY" --revision "$REVISION" --reason "Restore previous app"
```

If the previous pair fails its check, the current app stays active. Only over SSH, replace `back` with `force-back` to accept the risk of losing access. This skips provider validation and, if the Customer Portal file is damaged, the comparison of app IDs. Running device operations block Partner Center `switch` and `back`. Unknown results do not block them. Keep the previous app until you have checked those devices in Partner Center. The recovery commands `force-back`, `clear-app` and `clear` report device counts and proceed even when work is running or counts are unavailable. Customer Portal changes end organisation sessions. Verify consent in each directory and sign in again.

For MSP, a normal console switch returns automatically after 30 minutes without an administrator sign-in. If the current app has stopped working and you need a prepared app immediately, use the emergency command below. It checks the secret but **skips the trial and automatic return**. Keep SSH open and verify the app and assignments first. The ordinary SSH `switch` command refuses MSP.

```bash
KEY=AZURE_AD_CLIENT_SECRET
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" prepare "$KEY" --client-id '<new client ID>' --expires-at 2030-01-31T23:59:59Z --reason "Prepare emergency staff app"
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" review "$KEY" --reason "Review staff recovery"
REVISION='<revision from review>'
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" force-switch "$KEY" --revision "$REVISION" --reason "Recover staff sign-in"
```

If already prepared, start with `review`. Use the real expiry date. For a damaged MSP replacement file, restore a backup or use `clear-app AZURE_AD_CLIENT_SECRET` with a reason after verifying the original credentials. An SSH change of staff app ends staff sessions and requires a fresh administrator sign-in for the staff check. The recovery commands are audited. Verify sign-in before running `finish` with a fresh review revision.

For a new Partner Center or Customer Portal app use `prepare "$KEY" --client-id '<new client ID>' --expires-at 2030-01-31T23:59:59Z --reason "Prepare new app"` with the same script and your actual values. Enter the secret twice at the prompt. Review the reported impact. Use `switch "$KEY"` or `discard "$KEY"`, each with the reported `--revision` and a `--reason`. After verifying a sync or customer sign-in, run `review` again. Use its new revision with `finish "$KEY" --revision "$REVISION" --reason "Verified access"` to remove the previous pair for this change.

Use `clear-app "$KEY"` to remove only that app's prepared, active or finished replacement. This restores the original app including any saved override. Repeating the command preserves that override. If the original app is missing or its file cannot be read, the command keeps the replacement and tells you to restore the original first. A single-key `clear` removes only the original override and refuses to run while the key has a replacement.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear-app "$KEY" --reason "Restore one original registration"
```

If the replacement file cannot be read, check the encryption key and restore the backup first. To discard **Partner Center and Customer Portal** replacements and retain all original credentials, run the following command after verifying those credentials.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear apps --reason "Restore both original registrations"
```

Revert one original secret override to the environment bootstrap value:

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear AZURE_AD_CLIENT_SECRET \
  --reason "Revert to valid bootstrap credential"
```

If the original staff or Partner Center ciphertext or its pending journal is corrupt, clear all overrides. This discards all three whole-app replacements too. This also removes the saved customer app. It removes the accounting token only if the current key cannot read it and reports that removal. A readable accounting token stays in place. Before running it, check that the installation secrets are still valid in Entra and keep the customer app's client ID, a valid secret and its expiry date at hand to save it again:

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear all \
  --reason "Recover corrupt runtime credential store"
```

Check the bootstrap values in the environment file are valid before clearing overrides.
Recovery records the break-glass source, reason and no signed-in user actor.
For STYRIMP - Customer Portal, supply the client ID when replacing the secret. Clearing it
restores the installation pair or disables customer organisation sign-in if no pair exists.

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" replace CUSTOMER_PORTAL_CLIENT_SECRET \
  --client-id '<customer app ID>' --expires-at 2030-01-31T23:59:59Z --reason "Restore customer sign-in"
```

Alternatively, to remove the saved customer app:

```bash
sudo STYRIMP_INSTALL_ROOT="$ROOT" "$ROOT/current/deploy/client-secrets.sh" clear CUSTOMER_PORTAL_CLIENT_SECRET \
  --reason "Remove saved customer app"
```

An unreadable original `customer-app.json` never needs `clear all`. Remove it with the command
above or with **Remove app** in **Settings > App registrations**, then save it again under **Settings > Customer sign-in**.
Staff and Partner Center overrides stay in place.

The script leaves installation IDs, encryption and session signing keys unchanged.

### Back up and restore encrypted credentials

`backup.sh` produces `styrimp-client-secrets-<stamp>.tar.gz` alongside database,
uploads and the matching `styrimp-env-<stamp>.env`. Keep the archive and its key
together in restricted backups; both are required.

The optional [accounting connection](ACCOUNTING.md) stores its write-only token
in `accounting-token.json` in the same encrypted archive. The address, switches
and customer links are in the database. Pause accounting edits while backing up.
Restore the matching database, credential archive and key together. Restore
checks the encrypted accounting token if present. A token encrypted with another
key prevents the credential restore. Use the matching key and archive. After
key recovery, replace a removed token before making a new backup.
An archive without it removes the token.
A missing, unreadable or mismatched token prevents invoice reads. Verify the
address and links before resuming access. Replace or remove the token in
**Settings > Accounting**.

When restoring credentials or moving hosts, securely restore the matching
`CLIENT_SECRETS_ENCRYPTION_KEY` from the environment backup into the root-readable
environment file before running the following command.

```bash
stamp=20260101-030000
prefix=styrimp
sudo "$ROOT/current/deploy/restore.sh" "$ROOT/backups/$prefix-db-$stamp.dump" \
  "$ROOT/backups/$prefix-storage-$stamp.tar.gz" \
  --client-secrets "$ROOT/backups/$prefix-client-secrets-$stamp.tar.gz"
```

The script checks and unpacks the selected archives first and replaces the current data last.
See [Restore safely](#restore-safely).
Pause administrative changes and do not run recovery commands during restoration.
Credential archives exclude the lock file; extraction holds the lock and preserves
its inode, so concurrent writers cannot acquire a different lock.
The archive includes the separate encrypted STYRIMP - Customer Portal file. Restoring an older
credential archive without that file removes the saved app and restores the installation
values, if present. An unreadable customer file disables customer organisation sign-in
until repaired. Staff and Partner Center use their own file.
Without `--client-secrets`, existing overrides remain. A wrong key or tampered
archive fails closed; SSH recovery can clear overrides if needed.
The encrypted archive is taken under the credential lock before the database dump,
so it cannot contain a replacement without its prepare audit. Other operations may
continue afterward; the database can therefore contain later audit events than the
archived credential revision. Pause administrative changes for a matched point-in-time
restore. Old releases without this volume skip its archive during the first upgrade.

## Source for a modified build

Before building a fork, set `sourceRepository` in
`platform-frontend/lib/source.ts` to the public HTTPS repository URL without
credentials, a query or a fragment. Publish the exact corresponding source
under the tag `v<VERSION>`, where `VERSION` is the release file. Verify that
the link on `/legal` opens that tag without signing in. The repository must
serve tags at `/tree/v<VERSION>`. Empty or invalid addresses fall back to
the upstream STYRIMP repository. Rebuild the web image after changing the address.

A build that has no release tag must name its public commit, or the link opens a
tag that does not exist. Build the web image with
`--build-arg STYRIMP_REVISION=<40-character commit>` and check the link as above.
