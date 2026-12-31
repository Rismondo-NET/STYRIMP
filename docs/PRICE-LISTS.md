# License price lists

## Supported workflow

1. A partner administrator opens **Settings → Region**. The defaults are
   Austria (AT) and EUR for **Partner billing currency**. Review the counts of affected customers and products
   before changing either. The currency must match what Microsoft bills the partner. The count covers distinct product/SKU pairs in
   the affected current lists, including products that would lose a price.
2. In Partner Center, open **Pricing → Price lists** and export the **New
   Commerce** license-based list for each country shown in **Settings → Price
   lists**. Keep the unmodified CSV or the ZIP containing just that CSV.
3. Choose the export country and month, select the file and upload it. Check
   Recent imports for the result. A manual replacement with fewer than half
   the rows or any missing currency waits for review. Other successful uploads
   replace that country and month atomically. For a failed upload, check the indicated record and
   export again. Uploaded source files live under the API storage root.
4. In **Settings → Markup and customers**, save a default markup or set one for individual
   customers. Blank fields inherit defaults independently for country and markup. Zero is an explicit
   markup. Enable Billing for the customer to make the estimate available.
5. Sync licenses in the license console. Review **Billing** for
   active subscriptions and cumulative automatic renewals within 30, 60 and
   90 days. The billing date may be unknown. The displayed amounts are
   estimates, excl. VAT. The actual price stays fixed during a running term.

The UTC calendar month selects the list. A missing current list or currency
leaves prices on request. Older lists stay visible for diagnosis. There is no
country or currency substitution. The UI uses de-AT numbers, Europe/Vienna
timestamps and English labels. No tax calculation, payment or order occurs.

## Recurring license sales

In **Billing → Recurring sales**, a partner administrator can see estimates
for all active customers with licenses at today's list prices. Running terms keep their
original price. The estimates exclude VAT, Azure usage and actual invoices.

Each currency and billing cycle has its own total. A subscription billed
annually stays annual. Only subscriptions with a selling price and partner
cost count towards the amounts. Margin is the difference between the two.
The percentage uses the total selling price as its base and stays blank
when that price is zero or unknown.

**Incomplete** means a selling price is missing or the latest inventory
read failed, never succeeded or is more than 48 hours old. An outdated
inventory marks every total, because it can hide subscriptions. Open a row to
check the last successful read, missing markup and any known cost excluded
from the estimate. Choose **Open estimate** to check the subscriptions.
Sync licenses or check the current price list and markup as needed.

A customer with the Licenses module off appears only while active
subscriptions are stored. If its licenses were never read, a note counts it
as not included. Turn on Licenses and sync to add it.

Search, filter by billing cycle or select **Incomplete** to narrow the rows.
The totals still cover all listed customers. **Export CSV** includes all
matching rows in the selected order, with the chosen columns, currency,
cycle, completeness and read times. Keep the file with partner staff.

## License request estimates

The cart and **Review and submit** show the estimated selling price of new
licenses and added seats, excluding VAT. Customers see amounts only with
**Store prices** enabled. Increasing a subscription from 8 to 10 seats uses
the 10-seat tier for the 2 added seats. The existing 8 keep their running
term price. The estimate covers a full billing period without proration.

Totals stay separate by billing cycle and currency. A warning above an
incomplete total counts the items missing a price. Reductions, cancellations
and changes at renewal contribute no savings. Refunds depend on the return
window.

In **Orders**, open a purchase or seat change to see **Estimated today**.
Approving does not wait for the estimate. Partner
administrators see both selling price and partner cost. Each opening uses
the current month's list and the latest synced seat count. The amounts may
differ from the price when the request was sent or the price of the running
term. No estimate is saved with the request. Approval places no order.

## Quotations

Non-binding. Accepting does not place an order. Microsoft's prices at the time of ordering apply.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/quotations-dark.png">
  <img alt="Billing, Quotations of a fictional customer: a list with a draft, a sent, two accepted, a declined, a withdrawn, a superseded and an expired quotation, each with its monthly and annual total excluding VAT" src="images/quotations-light.png">
</picture>

1. Choose a customer in **Billing → Licenses**. Select **Create estimate**,
   add products and quantities, then choose **Save as quotation**. You can
   set a validity of 1 to 30 days (default 14) and include a customer note.
   **Download PDF** here still creates a one-off estimate without saving it.
2. Open **Billing → Quotations** and check the draft. Saving an edit updates
   all selling prices and starts the validity period again. Each saved version
   keeps its prices, even when the price list or markup changes. Totals exclude
   VAT and are separate for each billing period.
3. Enable **Store prices** for the customer. Choose **Send quotation** and confirm.
   The customer can now open **Quotations** in the portal and download the
   same PDF. STYRIMP sends no email.
4. Viewers can read quotations. A license manager or customer administrator
   with **Licenses** enabled and permission to request licenses can accept
   or decline, add a note and change
   the answer through the last valid day in Vienna, until requests are created.
5. On an accepted version choose **Create requests** and confirm. Check
   **Orders** for the local requests. Self-service approves them immediately.
   Approval mode leaves them waiting for staff approval. If any offer is
   unavailable, no requests are created. After expiry, make a new quotation.

**Revise quotation** starts another draft at current prices. The customer
can still answer the previous version until the replacement is sent.
If the customer accepts before you send, delete the new draft to create
requests from the accepted version, or withdraw the acceptance before
sending the revision. A declined or withdrawn version keeps that status.

You can withdraw sent or accepted versions and delete individual versions
after confirmation. A converted quotation stays with its request references
and can no longer be changed or deleted.

## Compare offers

In **Settings → Price lists**, choose **Compare lists** for an active upload.
The comparison uses the latest earlier active month for that country, even if
a month was skipped. “Nothing to compare” means no earlier list exists.
For a held or replaced upload, choose **Review list** or **Restore list**.
The totals compare it with the active upload for that same country and month.
Choose **View changes** before confirming. The review keeps the same baseline
while filtering and paging. Activation still checks that it is current.

Each list is a snapshot for today in UTC, limited to its own calendar month.
Past months use their last day and future months use their first day. This
compares the closing prices with those available now and gives both versions
of a replacement the same date. For example, on 17 March, February uses its
last day, both March uploads use 17 March, and April uses 1 April. A March
offer ending on 16 March is excluded, one starting on 17 March is included,
and one starting on 18 March will appear tomorrow. The comparison does not
summarise every price that applied at some point in a month.

Offers match by normalised product, SKU, term, billing plan, segment, currency
and both tier bounds. A different currency, term or tier creates separate
entries. The earliest inclusive end wins, then the latest start. Conflicting
costs or ERP prices tied on that range show **Cannot be compared**. The
conflicting side has no displayed amounts, even when the other list has no
such offer. Identical duplicates count once.

**Repriced** includes changes to partner cost or ERP alone. Amounts cover
the whole term before markup and VAT. The difference and percentage use
partner cost only. A zero old cost has no percentage. Search product or SKU
titles and IDs, or filter by change type. The counts above the filters always
cover both lists in full. Only partner administrators can see this comparison.

## License shop

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/license-shop-dark.png">
  <img alt="Customer portal, Licenses, Catalogue: licenses with a star for favourites, term and billing, seats and the button Add to request. Two licenses are marked as favourites" src="images/license-shop-light.png">
</picture>

The shop uses the customer's billing country, falling back to the partner
default when the customer has no override. It shows the month of the current
active list or, if missing, the newest earlier active list for that country.
Only Commercial rows effective today in UTC appear. The dates are inclusive.
Different tiers and currencies share one product and SKU entry with distinct
term and billing choices. An older list can supply names and terms while
prices stay on request. Only the separate `prices` module supplies estimates.

After publication the API reads the verified source through the same bounded
CSV and ZIP reader and saves a price-free projection next to the source as
`uploads/billing/{id:N}/catalog-v1.json`. A failure here leaves the published
price list intact. The first shop request rebuilds a missing projection,
including for earlier uploads. The storage service publishes the complete
file atomically. The API caches rows by upload ID for 15 minutes and checks
effective dates on each request. Replacing a list selects a new upload ID.

Optional `ProductTitle`, `SkuTitle` and `SkuDescription` provide display text.
The reader removes control characters and limits titles to 200 characters
and descriptions to 1,024. Missing titles fall back to the respective IDs.
The shop renders this content as text. A `Trial` or `Free` tag in the
semicolon-separated `Tags` column or a billing plan of `None` marks a free
offer. A SKU is a trial when all its current rows are free offers.
The shop hides these by default. Select **Show trials** to include them.

**Favourites.** Select the star next to a license to keep it, and switch on **Favourites** to show only
those. Favourites belong to you and the customer you are viewing. Nobody else sees them, and they follow
you to every device. The list keeps its order. A license that leaves the price list stays saved and comes
back when it returns. You can keep up to 200 per customer. If STYRIMP cannot read the list, the stars stay
hidden and the shop offers **Retry favourites**. Favourites change no price and send nothing to Microsoft.

## Format and matching

The limit is 96 MiB uploaded, 256 MiB expanded, 750,000 data records, 128
columns, 64 KiB per field and 256 KiB per record. ZIPs need one unencrypted,
non-link CSV at the root and a compression ratio at most 250 to 1. Use UTF-8
with optional BOM, commas and decimal points. Required headers are
`ProductId`, `SkuId`, `TermDuration`, `BillingPlan`, `Market`, `Currency`,
`UnitPrice`, `EffectiveStartDate`, `EffectiveEndDate` and
`ERP Price`. End and ERP values may be blank. An absent `Segment` column means Commercial. Blank terms or plans cannot match. Optional tier minimum and
maximum are read from `PricingTierRangeMin` and `PricingTierRangeMax`.
Unknown columns are ignored. Record numbers start with the header at 1.

The calculator multiplies the whole-term cost by (1 + markup / 100), divides
by the number of billing periods, rounds each unit half away from zero to
two decimal places and then multiplies by quantity. Totals group by cycle and
currency. No markup or no exact match gives “Price on request”. ERP is for
partner comparison only. Annual terms billed monthly use 12 periods.

**Assumptions to verify with a real export and subscription snapshot**

- Numeric SKU padding is immaterial. Product IDs come from `productId` or
  the first part of `offerId` in product:SKU:availability form. Conflicting
  identifiers disable matching. Names never match. Missing segment defaults
  to Commercial. Licenses and Billing prefer the calendar day in
  `commitmentEndDate`. For new commerce this day is inclusive, even when
  the final UTC second falls on the following day in Vienna. Legacy end
  dates are exclusive and are shown as supplied. If the day is absent,
  both pages use the UTC day of `commitmentEndDateTime`, then of the
  stored term end. Year 9999 means no end date and contributes no renewal. Unknown
  dates also stay out of renewal totals.
- Effective dates use ISO dates or timestamps, YYYYMMDD or M/D/YYYY, both
  ends inclusive. For overlaps the earliest end wins, then latest start. Conflicting amounts for the same winning range leave the item unpriced. US timestamps can use a 24-hour clock or AM/PM.
  Tier limits are inclusive quantities. Three-year annual and monthly
  billing use 3 and 36 periods. Trials and unknown cycles remain unpriced.
- The six European currencies can coexist in one market. Only the partner billing currency applies, including for foreign customers. Customer records have no stored Partner Center
  billing country in this version. Set explicit overrides where needed.

## Microsoft access

STYRIMP imports files you upload. It has no automatic price-list download,
callback or refresh token for this purpose. No app permission is needed.
Microsoft’s [price sheet API](https://learn.microsoft.com/partner-center/developer/get-a-price-sheet)
requires App + User. The [Partner Center app](APP-PARTNER-CENTER.md#permissions)
uses client credentials only.
