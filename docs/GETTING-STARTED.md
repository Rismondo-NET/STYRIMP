# Getting started

This guide takes you from an empty virtual machine to the first customer. Allow two to three hours the first time, most of it for the app registrations in Microsoft Entra ID and Partner Center. [Installation and operation](INSTALL.md) has every option and the recovery steps.

All pictures show fictional data. To click through the pages first, start the [demo](../README.md#try-it-without-a-tenant).

```mermaid
flowchart LR
  A[Prepare<br>VM, DNS name, certificate] --> B[Register<br>two apps]
  B --> C[Install<br>check, then guided setup]
  C --> D[Sign in<br>as Partner.Admin]
  D --> E[First use<br>customer, price list, backup]
```

## 1. Prepare

| You need | Details |
| --- | --- |
| A dedicated Linux VM | 2 CPUs, 4 GB memory, 20 GB disk. Ubuntu, Debian, Rocky Linux, AlmaLinux or RHEL in a [supported version](INSTALL.md#start-here) |
| A DNS name | For example `console.example.org`, pointing to the VM. Decide it now: the sign-in app needs the redirect address built from it |
| A certificate | From your certificate authority, for that name. For a test, STYRIMP can create its own |
| A Microsoft partner tenant | With administrators who can register apps and grant consent |
| A Partner Center account | A Global Administrator who is also a Partner Center administrator opens **App management** |

Have these values ready before you start the installer. Part 2 shows where each one comes from.

| Value | Source | Installer question |
| --- | --- | --- |
| DNS name and HTTPS port | Your DNS administrator | Console DNS name, HTTPS port |
| Certificate chain and key, or PFX and password | Your certificate authority | Certificate mode and files |
| Sign-in tenant ID and client ID | Sign-in app, **Overview** | Sign-in tenant ID, Sign-in client ID |
| Sign-in secret, expiry date | Sign-in app, **Certificates & secrets** | Sign-in secret |
| Partner client ID | Partner Center **App management** | Partner client ID |
| Partner secret, expiry date | Partner Center **App management** | Partner secret |
| Partner tenant ID | Partner Center app, **Overview** | Partner tenant ID |

## 2. Register two apps

Follow [Register the two apps](APP-REGISTRATION.md). It goes screen by screen, with what you should see and the usual errors.

| App | What it is for | Where |
| --- | --- | --- |
| Sign-in | People sign in with it. It carries the roles, such as `Partner.Admin` and `Customer.Viewer` | [Microsoft Entra admin center](https://entra.microsoft.com/) |
| Partner Center | STYRIMP reads customers, subscriptions and devices with it | Partner Center **App management** |

You need the DNS name from part 1 first. The redirect address is added to the sign-in app, and may wait until the installer prints it. Create the roles before you assign `Partner.Admin`.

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

   It asks for the DNS name, the certificate and the values of the two apps, and shows a summary before it changes anything. Copy the **redirect URI** it prints into the sign-in app under **Authentication > Web** if you have not added it yet.
4. In Entra under **Enterprise applications**, open the sign-in app and assign **Partner Admin** to yourself ([step 11](APP-REGISTRATION.md#part-1-sign-in-app)).
5. Copy `styrimp.env` from the installation folder (normally `/opt/styrimp`) to a safe place now. It holds the encryption key for stored secrets, and nothing else can recreate it. It also contains secrets in clear text, so protect the copy.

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
| Microsoft asks for admin approval or shows a consent message | Grant admin consent in the sign-in app ([step 8](APP-REGISTRATION.md#part-1-sign-in-app)) |
| "Your account signed in but has no STYRIMP role" | Assign the role in Entra, sign out and sign in again |
| "Sign-in did not finish" | Try again. If it repeats, run `sudo ./deploy/status.sh` and compare the app registration with [Register the two apps](APP-REGISTRATION.md#errors-in-part-1) |

## 5. Add the first customer

Open **Customers** and choose **Add customer**. Enter the customer's tenant ID. STYRIMP checks it with Partner Center. Then choose which services the customer sees. Nothing changes at Microsoft.

If Partner Center rejects the integration app, the page says so. Check the Partner Center app as described in [Register the two apps](APP-REGISTRATION.md#errors-in-part-2).

### Find a customer's tenant ID

In [Partner Center](https://partner.microsoft.com/dashboard) open **Customers**, select the customer and open **Account**. The **Microsoft ID** is the tenant ID. It is a GUID such as `11111111-2222-3333-4444-555555555555`. Do not use the domain name.

Source: [Get a customer by ID](https://learn.microsoft.com/partner-center/developer/get-a-customer-by-id). The label can change.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/customers-dark.png">
  <img alt="Customers page with a list of fictional customers and their services" src="images/customers-light.png">
</picture>

Open **Licenses > Subscriptions** and choose **Sync now**. The list shows seats, renewal dates and until when a subscription can be cancelled.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/subscriptions-dark.png">
  <img alt="Subscriptions with renewal date and cancellation deadline" src="images/subscriptions-light.png">
</picture>

### Customer staff

Today customer staff sign in to the same sign-in app as guests of your partner directory. STYRIMP has no separate customer sign-in. Follow these steps in order:

1. Finish [Register the two apps](APP-REGISTRATION.md) and sign in yourself first.
2. Follow [Restrict guest access to STYRIMP](GUEST-ISOLATION.md) before you invite anyone. Without it a guest can reach other resources in your directory. A first sign-in can also create the customer, so use a test customer with no real data for the first guest.
3. In Entra open **Users > New user > Invite external user** and invite the person with the work address from their own organization. The person accepts the invitation.
4. Open **Enterprise applications**, select the sign-in app, then **Users and groups > Add user/group**. Select the guest and one customer role: `Customer.Viewer`, `Customer.DeviceOperator`, `Customer.LicenseManager`, `Customer.BillingReader` or `Customer.Admin`. Take the smallest role that fits. Never give a guest a partner role.
5. Send the person the console address.

What happens at the first sign-in, from the code:

- STYRIMP takes the customer's tenant from the guest's home organization. It does not use the e-mail domain.
- If that tenant is not a customer in STYRIMP yet, STYRIMP asks Partner Center. If Partner Center confirms it, STYRIMP creates the customer and records it in the activity log. You can add the customer first under **Customers**. It is not required.
- A customer created this way starts with **Devices** only. Open **Customers** and choose the other services.
- If Partner Center does not confirm the tenant, the person sees "Your organisation is not registered. Please contact your partner." No customer is created.
- A suspended customer is rejected on every request.

What the person sees depends on the role. The portal shows only their own tenant and only the services you turned on. The partner console and other customers are blocked. The roles are listed in [API](API.md#request-context-and-role-model).

This is how STYRIMP works in this release. Not confirmed on a live tenant: that a guest's token carries the claims STYRIMP reads (tenant, object ID, e-mail). Test with one guest.

## 6. Upload a price list

First open **Settings > Region** and set your partner billing country and currency. The default is Austria and EUR. A price list in another country or currency is not used, and customers then see "Price on request". Then export the license price list from Partner Center and upload it under **Settings > Price lists**. It is used as soon as the upload has been read. Set your markup under **Settings > Markup and customers**. Without a markup, customers see "Price on request". [Price lists](PRICE-LISTS.md) explains the format.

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

Do this before real customers depend on the system. Under **Settings > Backups**, choose **Back up now** and turn on the daily one. Copy the files to another computer. They contain secrets, so protect them. Keep the copy of `styrimp.env` from step 3 with them. Then [test a restore](INSTALL.md#backups) before real customers depend on the system.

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
