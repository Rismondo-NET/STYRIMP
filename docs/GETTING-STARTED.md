# Getting started

This guide takes you from an empty virtual machine to the first customer. Allow about an hour, most of it for the app registrations in Microsoft Entra ID. [Installation and operation](INSTALL.md) has every option and the recovery steps.

All pictures show fictional data. To click through the pages first, start the [demo](../README.md#try-it-without-a-tenant).

```mermaid
flowchart LR
  A[Prepare<br>VM, DNS name, certificate] --> B[Register<br>two apps in Entra ID]
  B --> C[Install<br>check, then guided setup]
  C --> D[Sign in<br>as Partner.Admin]
  D --> E[First use<br>customer, price list, backup]
```

## 1. Prepare

| You need | Details |
| --- | --- |
| A dedicated Linux VM | 2 CPUs, 4 GB memory, 20 GB disk. Ubuntu, Debian, Rocky Linux, AlmaLinux or RHEL in a [supported version](INSTALL.md#start-here) |
| A DNS name | For example `console.example.org`, pointing to the VM |
| A certificate | From your certificate authority, for that name. For a test, STYRIMP can create its own |
| A Microsoft partner tenant | With an administrator who can register apps and grant consent |

## 2. Register two apps

Do this in the [Microsoft Entra admin center](https://entra.microsoft.com/) of the partner tenant. Write down the tenant ID, client ID and secret of each app. The [install guide](INSTALL.md#two-separate-app-registrations) lists every field.

| App | What it is for |
| --- | --- |
| Sign-in | People sign in with it. It carries the roles, such as `Partner.Admin` and `Customer.Viewer` |
| Partner Center | STYRIMP reads customers, subscriptions and devices with it |

## 3. Install

1. Download the archive and its checksum from [Releases](https://github.com/Rismondo-NET/STYRIMP/releases) to the VM. Verify and unpack them:

   ```bash
   sha256sum --check styrimp-X.Y.Z.tar.gz.sha256 &&
     tar -xzf styrimp-X.Y.Z.tar.gz &&
     cd styrimp-X.Y.Z
   ```

   Stop if the first command does not say `OK`.
2. Check the VM. This changes nothing. Fix everything marked **Blocked**.

   ```bash
   sudo ./deploy/install.sh --check
   ```

3. Start the guided setup. Add `--install-docker` if Docker is missing.

   ```bash
   sudo ./deploy/install.sh
   ```

   It asks for the DNS name, the certificate and the values of the two apps, and shows a summary before it changes anything. Copy the **redirect URI** it prints into the sign-in app under **Authentication > Web**.
4. In Entra under **Enterprise applications**, open the sign-in app and assign **Partner.Admin** to yourself.

If setup stops halfway, run the same command again. It continues where it stopped.

## 4. Sign in

Open the address printed by setup and choose **Sign in with Microsoft**.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/sign-in-dark.png">
  <img alt="Sign-in page with the button Sign in with Microsoft" src="images/sign-in-light.png">
</picture>

| You see | Do this |
| --- | --- |
| A certificate warning | Stop. Check that the certificate covers the DNS name and that your computer trusts its issuer |
| "Redirect URI mismatch" from Microsoft | Compare the redirect URI in Entra with the one printed by setup, including the port |
| "Your account signed in but has no STYRIMP role" | Assign the role in Entra, sign out and sign in again |

## 5. Add the first customer

Partner administrators can open **Customers** → **Partner Center customers** to see which tenants are already in STYRIMP. Open a row to copy the tenant ID or domain. A possible duplicate is a prompt to compare tenant IDs. This list changes nothing.

Open **Customers** and choose **Add customer**. STYRIMP checks the tenant with Partner Center. Then choose which services the customer sees. Nothing changes at Microsoft.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/customers-dark.png">
  <img alt="Customers page with a list of fictional customers and their services" src="images/customers-light.png">
</picture>

Open **Licenses > Subscriptions** and choose **Sync now**. The list shows seats, renewal dates and until when a subscription can be cancelled.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/subscriptions-dark.png">
  <img alt="Subscriptions with renewal date and cancellation deadline" src="images/subscriptions-light.png">
</picture>

To let the customer's staff in, assign them a customer role in Entra. They sign in at the same address and see only their own tenant.

### Optional software reporting

In FLYTIMP, open **Automation > API access & reviews**. Create a credential for this customer
only with **reporting:read** and **update-health:read**. In STYRIMP as a partner administrator,
open **Settings > Integrations > FLYTIMP** and choose the customer. Enter the HTTPS address,
credential and optional expiry date. Select **Test connection**, check the matched customer
and tenant ID, then **Save connection**. Select **Open portal access** and turn on
**Software deployment** to share the report. Changing the address or matched customer
turns sharing off. After unlinking, revoke the credential in FLYTIMP too.

## 6. Upload a price list

Export the license price list from Partner Center and upload it under **Settings > Price lists**. It is used as soon as the upload has been read. Set your markup under **Settings > Markup and customers**. Without a markup, customers see "Price on request". [Price lists](PRICE-LISTS.md) explains the format.

For optional [Azure costs](AZURE-COSTS.md), arrange consent for the Partner Center integration app, enable **Billing > Azure sync** and select **Sync now**. Review provisional estimates under **Billing > Azure**. Filter by subscription before downloading the CSV.

In **Customers**, select a row to open its details. Use the switches to grant **License billing** and **Azure billing** separately. Azure billing starts off for existing customers. Billing readers and customer administrators can see the permitted reports. To price Azure usage separately, enter an Azure markup on the customer page or in **Settings > Markup and customers**. Without either Azure rate, the license rate applies. Enter 0 for no markup.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/price-lists-dark.png">
  <img alt="Price lists page with the active list for each country" src="images/price-lists-light.png">
</picture>

## 7. Handle a request

A customer adds a product or a change to the cart and submits it. It appears in **Orders**. Approve it, place the order in Partner Center and choose **Mark completed**. STYRIMP does not order anything itself.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/orders-dark.png">
  <img alt="Orders with requests to approve, reject or complete" src="images/orders-light.png">
</picture>

## 8. Turn on backups

Under **Settings > Backups**, choose **Back up now** and turn on the daily one. Copy the files to another computer. They contain secrets, so protect them. Then [test a restore](INSTALL.md#backups) before real customers depend on the system.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/backups-dark.png">
  <img alt="Backups page with the daily schedule and the list of backups" src="images/backups-light.png">
</picture>

## Keep it running

| Task | Where |
| --- | --- |
| Update | **Settings > Platform updates**. STYRIMP backs up the database, tries the new version and goes back by itself if it does not start. [Details and updates without internet](INSTALL.md#platform-updates) |
| Go back after a successful update | There is no button for it. Install the older version on a new VM and restore the backup from before the update, as described in [Moving to another host](INSTALL.md#moving-to-another-host). Everything entered after that backup is lost |
| Renew the certificate | **Settings > Certificate** or [on the server](INSTALL.md#certificates) |
| Replace a client secret | **Settings > Client secrets**. The console warns 30 days before one expires |
| Move to another server | [Moving to another host](INSTALL.md#moving-to-another-host) |

## If something does not work

1. Run `sudo ./deploy/status.sh` in the unpacked release folder. It names the part that is not ready and prints no secrets.
2. An update was interrupted: `sudo ./deploy/update.sh --resume`.
3. Sign-in fails after a secret expired: [replace it on the server](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable).
4. Still stuck: [open an issue](https://github.com/Rismondo-NET/STYRIMP/issues/new/choose) without private data.
