![STYRIMP. Your inbox isn't a service portal. Three forwarded mails about a laptop become one service request.](docs/images/styrimp-header.png)

# STYRIMP

STYRIMP is a self-hosted portal for Microsoft Cloud Solution Provider (CSP) partners. Your staff manage customers in the partner console. Each customer signs in to a portal that shows only its own tenant.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/overview-dark.png">
  <img alt="Partner console, Overview: licenses, Azure, devices and open orders of a fictional customer, with the points that need attention" src="docs/images/overview-light.png">
</picture>

All pictures show fictional data.

## What it does

| Area | What you can do |
| --- | --- |
| Licenses | See every subscription with renewal dates and cancellation deadlines, browse the price list, keep favourites and send a request. Save a non-binding quotation that the customer accepts or declines |
| Orders | Approve, reject or complete requests. The customer sees the history and, once mail is set up, gets a message. Customers also ask for changes to people, licenses, mailboxes and groups. Staff make them by hand in Microsoft 365 and mark them done |
| Azure | See Azure plans and subscriptions, request a new one and review usage estimates |
| Devices | Register Windows Autopilot devices from a CSV file, remove or move selected devices |
| Billing | Set license and Azure markups and portal access separately for each customer. Upload price lists, send quotations and enable [automatic Azure costs sync](docs/AZURE-COSTS.md). Compare what [Microsoft billed you](docs/PARTNER-INVOICES.md) per customer. Show [customer invoices](docs/ACCOUNTING.md) from your accounting system, read-only |
| Administration | Customer approvals and roles in STYRIMP, staff roles in Entra ID, customer tags, app registration checks and replacement, notifications, certificate, backups, updates, API access and an activity log |

**STYRIMP never orders or cancels anything at Microsoft.** It records requests, and a partner administrator orders in Partner Center. Device changes reach Microsoft only after you turn them on. STYRIMP issues no invoices and takes no payments: Billing shows estimates, Microsoft's invoices to you and, if you connect an accounting system, your invoices to customers.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/subscriptions-dark.png">
  <img alt="Customer portal, Licenses: subscriptions with renewal date, cancellation deadline and a request button" src="docs/images/subscriptions-light.png">
</picture>

## Try it without a tenant

With Node 24, from the source folder:

```bash
cd platform-frontend
npm ci
npm run demo
```

Open http://127.0.0.1:3000/preview/admin-overview. The demo runs on your computer with invented customers. It connects to nothing. Your browser remembers only the demo cart and display choices.

## Install it

**Check this first.** STYRIMP needs a Microsoft partner account that can use the Partner Center API: a direct-bill CSP partner or an indirect provider. An indirect reseller does not qualify. You also need someone who can register apps and grant consent in your partner tenant.

You need a dedicated Linux virtual machine with 2 CPUs, 4 GB of memory and 20 GB of disk, and a DNS name with a certificate. A Linux system container also works, see [part 1](docs/GETTING-STARTED.md#1-prepare). Never install STYRIMP on the hypervisor itself.

1. **Check the VM and get your sign-in addresses.** Download `styrimp-X.Y.Z.tgz` and its `.sha256` file from [Releases](https://github.com/Rismondo-NET/STYRIMP/releases) to the VM. Stop if the first command does not say `OK`. If `sudo` or another tool is missing, see [part 1](docs/GETTING-STARTED.md#1-prepare).

   ```bash
   sha256sum --check styrimp-X.Y.Z.tgz.sha256 &&
     tar -xzf styrimp-X.Y.Z.tgz &&
     cd styrimp-X.Y.Z &&
     sudo ./deploy/install.sh --prepare
   ```

   Fix any `blocked` checks. Enter the console DNS name. Setup uses ports 443 and 80 if free, saves the addresses and prints a sheet for the app registrations. For other ports or extra host names, add `--advanced`. To correct an address, run `--prepare` again. If the VM needs Docker, add `--install-docker` here and in step 3. Docker installation waits for your approval in step 3.

2. **Register two apps.** Follow [Register the apps](docs/APP-REGISTRATION.md). Copy the Web addresses under **STYRIMP - MSP** into Entra. Create **STYRIMP - Partner Center** in Partner Center. Keep the tenant ID, client IDs, secret values and expiry dates safe. **STYRIMP - Customer Portal** can wait. Customer access needs it.
3. **Install.** Copy the certificate chain and key, or the PFX file, to the VM first. For a test, STYRIMP can create its own. Press Enter to use your saved answers. Supply the certificate and the two apps. Setup checks each app as you enter it. Review the summary and type `install` to approve. If you get disconnected, rerun the command and enter the secrets again. Add `--advanced` for optional settings such as expiry dates, or record the dates later in **Settings > App registrations**.

   ```bash
   sudo ./deploy/install.sh
   ```

4. **Sign in** as a partner administrator at the address printed after **Machine installed**. **Overview** then shows what is left to do, up to your first customer.

Customers sign in with their own organisation account, and a partner administrator approves each person. Guest sign-in has ended. Before you update an older installation, [prepare staff and move customer accounts](docs/INSTALL.md#before-updating-to-0421-or-later).

[Getting started](docs/GETTING-STARTED.md) explains the same path with pictures and the usual errors.

## Documentation

- [Getting started](docs/GETTING-STARTED.md): installation and first use, with pictures
- [Register the apps](docs/APP-REGISTRATION.md) covers [STYRIMP - MSP](docs/APP-MSP.md), [STYRIMP - Partner Center](docs/APP-PARTNER-CENTER.md) and [STYRIMP - Customer Portal](docs/APP-CUSTOMER-PORTAL.md) for customer access.
- [Installation and operation](docs/INSTALL.md): every option, certificates, backups, updates, recovery
- [Retire guest accounts](docs/GUEST-ISOLATION.md)
- [Price lists, estimates and quotations](docs/PRICE-LISTS.md)
- [Azure costs](docs/AZURE-COSTS.md) and [Microsoft invoices](docs/PARTNER-INVOICES.md)
- [Customer invoices from an accounting system](docs/ACCOUNTING.md)
- [API](docs/API.md), including read-only access for other systems
- [Changelog](CHANGELOG.md)

## Help and contributing

[Open an issue](https://github.com/Rismondo-NET/STYRIMP/issues/new/choose) for a question or a problem. Leave out customer data. Report security problems [privately](SECURITY.md). [Contributing](CONTRIBUTING.md) explains how to build and test.

STYRIMP belongs to the IMP family with FLYTIMP (software deployment) and VERNIMP (certificates). Each product runs on its own.

[Third-party notices](THIRD-PARTY-NOTICES.md). STYRIMP is not a Microsoft product.

## License

Copyright 2026 the STYRIMP authors

STYRIMP's own code is licensed under [AGPL-3.0-only](LICENSE). Third-party software, fonts and brand artwork retain their own terms. See [Third-party notices](THIRD-PARTY-NOTICES.md).
