# Microsoft invoices

**Billing > Microsoft invoices** shows what Microsoft charges you, the partner: the monthly
invoices that Microsoft sends to your company, with every line, a comparison with the seats
and prices STYRIMP knows, and a report of unusual costs. It is not an invoice to a customer.
Only partner administrators (`Partner.Admin`) can see it. Customers, customer users and
partner device operators never see the page, its data or its search entry.

STYRIMP reads the invoices automatically. This optional connection starts off. Live Microsoft
behaviour has not been verified. In particular, Microsoft's invoice list may lack a current
invoice. Compare it with Partner Center, and [import a missing invoice by number](#import-one-invoice).

## Entra administrator

STYRIMP reads the [invoice list](https://learn.microsoft.com/partner-center/developer/get-a-collection-of-invoices)
from Partner Center with client credentials. For [invoice lines](https://learn.microsoft.com/graph/api/partners-billing-billedreconciliation-export?view=graph-rest-1.0),
the same app needs the Microsoft Graph **application** permission `PartnerBilling.Read.All`
with admin consent in the partner directory. This gives read access across the **whole
partner account**. Reuse the Azure usage grant if present. Otherwise follow
[the permission steps for Azure costs](AZURE-COSTS.md#entra-administrator).
Azure sync can stay off.

## Partner administrator

1. Enable background jobs in **Settings > General** and allow the [outgoing connections](INSTALL.md)
   from the API.
2. Open **Billing > Microsoft invoices**, turn on **Import Microsoft invoices daily** and
   choose **Check now**.
3. Check **Status**, **Last successful import** and the list. Open an invoice to see its lines.

The worker checks for due work every minute. After a complete check the next one is
due at 04:00 UTC. The import shares one export slot with the Azure cost sync, so the two never
run at the same time, and it waits while an Azure export is in progress.

**First run.** STYRIMP reads the invoices of the current month and the 23 months before it,
newest first, one invoice at a time. It asks Microsoft to prepare each file and waits as long
as Microsoft asks. After saving an invoice, the worker waits at least five minutes before
starting the next automatic import. The history can take hours or days to fill in.
**Check now** is available again after a delay that Microsoft asked for has passed.

Turning the import off stops new requests. Invoices already imported stay available and the
24-month cleanup keeps running. Entra consent is not changed.

### Import one invoice

If Microsoft's list lacks an invoice, choose **Import one invoice** and enter the invoice
number and its issue date (DD.MM.YYYY) from Partner Center. The date must be within the last
24 months. An amendment has its own invoice number. Credit, adjustment and void notes are
separate documents with their own dates. STYRIMP refuses numbers it knows to be unsupported.
An invoice that is stored with a difference to the listed amount is compared with that amount again.
If STYRIMP already has lines of an invoice and no listed amount to check new ones against, the
request is refused. Choose **Check now**: it reads the invoice again while Microsoft's list shows it.
An invoice that is not on Microsoft's list has no listed total to check against, so it stays
**Not verified**. The next daily check imports it again with the listed total if the list shows
it later. The worker checks for queued requests every minute.

## Reading the invoices

The list shows the invoice number, issue date, total with its currency, the number of lines
and a state. Invoices in different currencies are never added up.

| State | Meaning |
| --- | --- |
| Checked against Microsoft's list | The lines add up exactly to the total (or the subtotal) that Microsoft's list shows for this invoice, with the same date and currency. |
| Not verified | The lines are shown as imported, but they do not match a listed amount now. The comparison cannot rely on them. |
| Extra copy | A second spelling of a number that is stored already. It is not counted. |

### When the lines do not add up

If every file and every line can be read and only the sums differ from the listed amount,
STYRIMP stores the invoice as **Not verified**. The page shows the **listed amount**, the
**sum of the lines** and the exact **difference**: the listed amount minus the sum, in the
currency of the invoice. The sum is the total with tax or the subtotal before tax, whichever
is closer to the listed amount. The difference is also shown beside the state in the list, at
the top of the page and in **Settings > Connection status**, which names up to three
differences without invoice numbers. It is not reported as a failed
import. **Status** reads **Not verified** and **Last successful import** does not move for it.
A real failure of the same or another invoice stays visible beside it.

Compare the invoice and its reconciliation file in Partner Center. STYRIMP checks the invoice
again while the import is on and Microsoft's list shows it: once a day, and when you choose
**Check now**. When the lines then add up, the invoice is checked against Microsoft's list and
the difference is gone. If Microsoft changes the listed amount, the difference follows at the
next check of the list. If the new amount equals the stored sum, the invoice is read again
right away. If Microsoft changes the date or currency, no difference is shown, because amounts
in different currencies are never compared.

An unverified invoice is left out of verified totals, the comparison with seats and prices,
**Billed cost**, **Unusual costs** and the covered months, and the count under
**End service**. An older STYRIMP version that reads the same database also shows it as
**Not verified**.

**Stored lines are replaced only by an export that adds up** to the listed amount. A later
export that does not add up changes nothing but the listed amount. So the lines and the
difference shown come from the first export STYRIMP stored, not necessarily from the newest.

The same applies to an invoice that was verified and then changed in Microsoft's list. It
shows as **Not verified** and keeps its verified lines until a newer export adds up. The page
shows the verified sum of the lines and, when the date and currency still match, the new listed
amount and the difference. A verified invoice whose listed amount did not change stays as it
is when an export does not add up: the import stops with **Listed amount**
(see [below](#when-an-import-fails)). Damaged, empty, oversized, incomplete or
undownloadable files, another currency or invoice number and unreadable lines also still stop
the import.

### One number in two spellings

Earlier versions, including 0.4.20, could store one invoice twice when its number was written with another case.
STYRIMP counts such an invoice once: the verified copy first, then one that was verified
before, then the newest. The other copy shows as **Extra copy**. It keeps its lines, is not
counted anywhere and loses its verification at the next check of the list.

### Going back to an older version

Earlier versions, including 0.4.20, do not know which lines were verified before. Their
**Import one invoice** can replace the kept lines of a **Not verified** invoice with an export
that was never checked against a listed amount. After going back to such a version, do not use
**Import one invoice** for an invoice that showed **Not verified** before.

STYRIMP keeps each occurrence of an identical line, including zero amounts and negative
refunds. An import that adds up replaces the lines of an invoice together. It never adds
another copy of those lines. A zero total still needs at least one line.

Open an invoice for its lines. The first 50 load with the page and the next 50 load when you
scroll down. If an import replaces the invoice while you scroll, the page restarts
at the first 50 lines with your filters. If loading fails, use **Retry loading lines**.
When automatic loading is unavailable, use the button below the lines.
Filter by customer and by charge type. Capitalization does not affect the filter. A charge type is shown in plain words, for
example **Billing period charge** for `cycleCharge`, with Microsoft's own word below it. A word
STYRIMP does not know is shown unchanged. Every line shows its customer, product, charge
period, quantity, unit price, subtotal, tax and total. Credits are negative. A customer that
is not in STYRIMP is shown as **Unknown customer** with the start of its tenant ID.

**Export CSV** downloads all lines that match the current filter, including the lines you have
not scrolled to. It includes the pricing currency and exchange rate. Every export is recorded in **Activity**. Text cells are protected against
spreadsheet formulas.

## Comparison

If Microsoft changes the listed date, currency or amount, the previous import becomes
**Not verified** and its lines stay until a replacement is checked successfully. A new amount with the same date
and currency shows as a [difference](#when-the-lines-do-not-add-up). A failed retry leaves
the previous lines available for inspection. An invoice that later disappears from the list keeps
its last result, because Microsoft's list may be incomplete.

STYRIMP keeps the first seat quantity observed for each subscription on each UTC day.
Later syncs update the monthly seat comparison without overwriting that evidence.
Days without a reading remain unknown. Older monthly snapshots can establish only
the day on which they were read.

The **Comparison** tab of an invoice compares, per customer and subscription, the billed
subtotal before tax with the amount STYRIMP expects from the opening-day seat count, the price
list of the purchase month, the term and the billing plan. It can only check a regular seat
charge for which it has all of this. The result for a subscription is one of three:

| Result | Meaning |
| --- | --- |
| Matches | The billed amount equals the expected amount within one cent per invoice line. |
| Difference | The billed amount is higher or lower than the expected amount by more than that. It is a hint to look at the lines in Partner Center. It does not say that Microsoft or STYRIMP is wrong. |
| Cannot be checked | STYRIMP lacks evidence. The reason is shown: for example the invoice is not verified, the customer is not known, credits or adjustments are involved, the seat count of the opening day or the price is missing, or the term or billing plan cannot be confirmed. This is not a warning. |

A customer's result and the invoice result take **Cannot be checked** first, then **Difference**.
Billed, expected and difference are before tax. Tax is shown separately. Credits, promotions,
mid-term seat changes without dated events, Azure usage and charges that start before STYRIMP
had seat data cannot be checked.

## Unusual costs

**Unusual costs** looks at one finished month. For each known customer and currency it compares
the month with the median of the three months before it. A customer is listed when the cost is
more than 50 percent and more than 100 (in the billing currency) above that median, or when it
has at least five seats more. The drawer shows what changed, the charges that differ from the
latest earlier month at the usual cost, and the lines behind the change with their charge types,
so one-time purchases are easy to recognise.

The report appears only when STYRIMP has imported and verified four consecutive finished
months, Microsoft's invoice list could be read, and the last successful check is less than
48 hours old. Otherwise the page says why and shows no list. A quiet report does not prove that
Microsoft listed every invoice. Legacy recurring invoices are left out.

## Billed cost

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/billed-cost-dark.png">
  <img alt="Billing, Microsoft invoices, Billed cost: two months compared for a fictional customer, with a total per currency and billing kind and a table of products with amounts and differences" src="images/billed-cost-light.png">
</picture>

**Billing > Microsoft invoices > Billed cost** shows what Microsoft billed you for one customer
in two months, product by product. Choose the customer in the top bar, then **Earlier month** and
**Later month**, and choose **Compare months**. Without a choice, the two latest months with verified invoices are shown. Each
product row has the amount and quantity of both months and the difference. A total per
currency and billing kind stands above the table. Only partner administrators can open it.

The page uses only the lines of verified invoices. It never uses seats, price lists or markup
and estimates nothing. These rules keep the numbers honest:

- **The month** is the month in which Microsoft issued the invoice, the same month as in
  Unusual costs. The charge period printed on a line plays no part. The page says so.
- **No data is not zero.** A month without a verified invoice, and a currency without a verified
  invoice in that month, show **No data** and no difference. An invoice that is **Not verified**
  is left out, and the page says how many. A month with invoices but no line for a product shows **Not billed**.
  STYRIMP can only count invoices it has imported, and a month may have more than one.
- **Currencies** are never added or compared. A product billed in two currencies has two rows
  and two totals.
- **Billing kinds** are kept apart: **Monthly**, **Billed once** (yearly and three-year charges
  billed in full up front) and **One-time or other**. A yearly renewal therefore never looks like
  a jump in the monthly cost, and each kind is compared only with the same kind.
- **Credits and other charges** are part of the amount. A credit is a negative line or one with
  a credit reason. Another charge is a line that is neither new, a renewal nor a cycle charge, for
  example seats added during a term. Open a product to see both apart. The **quantity** counts
  regular charges only, so a credit or an added seat does not count a seat twice.
- **Lines without a customer** matched no customer in STYRIMP when they were imported. They are never
  guessed. The page shows how many there are and links to the invoices where they appear as
  **Unknown customer**.
- At most 500 products are listed. Those that can be compared come first, largest difference first. The totals always cover every line.

Months that have data are listed under **Verified invoices exist for N of 24 months**. See the
[API](API.md#billed-cost-history).

## Keeping the data

STYRIMP keeps the invoices and lines of the current month and the 23 before it. The cleanup
runs daily, also while the import is off, removes one expired issue month per day and records
only the counts in **Activity**. If the clocks of the application and the database differ by
more than an hour, cleanup waits until they are corrected. The data stays at Microsoft.
A void note removes the invoice it voids and its lines.

## When an import fails

Read the explanation and next step under **Import failed**. Use **Copy line** to send
support the stage and reason. If clipboard access is blocked, select the support line
and copy it manually. It contains only fixed codes and, for a field error, the field
name. Keep the invoice, customer information and download links private.

| Where it stopped | What to check |
| --- | --- |
| File list or download | Microsoft may have reported no data, omitted the file list, supplied an unsupported address or interrupted the transfer. Wait for the next attempt. |
| Slow download | Each file may take three minutes and all files of one invoice 15 minutes. If the connection was too slow for the export (`download-too-slow`), check how fast this server downloads from Microsoft storage and whether a proxy or firewall slows HTTPS down. The running export tries again by itself once the connection is better. **Check now** is for after it has finished or expired; until then STYRIMP refuses it. |
| File check | STYRIMP needs every file. An empty, damaged or oversized part stops the import, even when the other files are readable. |
| Invoice line | Check the named field in the billed invoice reconciliation file in Partner Center. A line can also have dates in the wrong order or a total more than 0.02 away from its subtotal plus tax. |
| Listed amount | Neither sum matched exactly for an invoice that is verified, which [stays as it is](#when-the-lines-do-not-add-up). Compare the invoice and reconciliation file, including tax and adjustments. The message gives only the closer difference by range in invoice currency and whether the file had one line or several. |
| Replacement | Check the issue date, currency, verification and number of lines against the previous import. The earlier lines remain available. |
| Saving | Check disk space and the database. If the message names duplicate tenant records, review the customer records. |

Microsoft describes [invoice-only tax and differences caused by rounding](https://learn.microsoft.com/en-us/partner-center/billing/read-your-bill).
As a made-up example, two lines add up to 20.00 before tax and 22.01 with line taxes.
A listed amount of 20.00 verifies the subtotal. A listed amount of 22.00 matches
neither sum, so the invoice is stored as **Not verified** with a difference of -0.01.
Check the [charges and credits](https://learn.microsoft.com/en-us/partner-center/billing/recon-file-charge-types)
and any [adjustments in the listed amount](https://learn.microsoft.com/en-us/partner-center/developer/invoice-resources).
STYRIMP does not infer a missing tax or adjustment from the difference.

After a failure the worker normally continues in 15 minutes. A wait requested by
Microsoft takes precedence. A temporary failure with an active export can resume it.
Automatic checks skip other failed invoices for the rest of the UTC day. After fixing
the problem, choose **Check now** to include those invoices again. STYRIMP reads the
list and retries eligible invoices one at a time, keeping the usual pauses and any
wait Microsoft requested. If a repeat import fails and STYRIMP skips the invoice, the
comparison waits. During a temporary interruption the previous comparison can stay
available while STYRIMP retries the export, as long as the stored invoice still matches
the listed date, currency and amount. When **Import one invoice** succeeds with a
verified amount, the comparison for that invoice is available again immediately. Other
skipped invoices stay skipped. The daily reset and **Check now** clear the whole list
of skipped invoices. Earlier failures are recorded in **Activity**.

| Status or symptom | What to do |
| --- | --- |
| Off | Complete consent, then turn the import on. |
| Waiting for first import or Queued | Allow a worker cycle. Check background jobs if it stays queued. |
| Importing | Wait for Microsoft to prepare the file. An interrupted import resumes. |
| Up to date | Compare the list with Partner Center. A missing invoice can be imported by number. |
| Import failed: the invoice list could not be read | Try again later, or import the invoice by number. Microsoft's list may not show current invoices. |
| Import failed: check the integration app and billing permission | Recheck the app ID, the Application permission and the tenant consent in [Azure costs](AZURE-COSTS.md#entra-administrator), and the current secret. Then choose **Check now**. |
| Import failed without details | An older installation may have saved only a general failure. Check the next import for a more specific reason. |
| Microsoft asked STYRIMP to wait | Wait until the shown time. **Check now** and **Import one invoice** are available afterwards. |
| An invoice is Not verified | It was imported by number, does not match the listed total, or Microsoft's list changed after it was verified. A shown [difference](#when-the-lines-do-not-add-up) is checked again automatically. Compare it with Partner Center. |
| Billed cost says No data for a month | Import the invoice of that month, or wait for the daily import, and wait until it is checked against Microsoft's list. |
| No unusual costs report | Import four consecutive finished months and wait for a successful check. |
| **Check now** is refused | Turn the import on, enable background jobs and wait for a running export or the one-minute pause. |
