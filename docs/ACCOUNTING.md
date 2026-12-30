# Customer invoices from an accounting system

STYRIMP can read invoices, credit notes, open balances and PDFs from a service
that implements the [accounting interface](accounting-interface.openapi.yaml).
The service remains the source of the figures. STYRIMP issues no invoices, takes
no payments and sends no changes. **Microsoft invoices** show what Microsoft
charges the partner and stay separate.

## Set up the connection

Accounting starts off on new installations and upgrades. A partner administrator
can set it up in **Settings > Accounting**.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/accounting-dark.png">
  <img alt="Settings, Accounting with a fictional service address, the saved token, the switch Read customer invoices and the list of customers with their customer numbers" src="images/accounting-light.png">
</picture>

1. Enter one HTTPS address, including the port if needed. Leave out paths and
   sign-in details. Turn on **Allow private address** only for a trusted private
   service. The address check applies to every connection.
2. Enter a read-only bearer token, turn on **Read customer invoices** and choose
   **Save settings**. The token is write-only and encrypted in the client secret
   volume. Changing the address requires a new token. Removing the token turns
   off the connection. Revoke the old token at the service too.
3. Choose **Check connection**. This reads only the interface version, source
   and time zone, at most once a minute. It cannot verify a customer number.
4. Search the customer list, open the customer and check the tenant ID. Enter
   the exact number from the service, including leading zeros. Choose **Link
   number**. Each number can belong to one customer only. Before switching to a
   different system, unlink the old numbers and verify the new ones there.
5. Check **Billing > Customer invoices** for the selected customer. To grant
   portal access, turn on **Invoices** in that customer’s **Portal permissions**.
   It starts off. Customer administrators and billing readers then see
   **Billing > Invoices**. Customer administrators can turn it off again in
   **Portal modules**.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/customer-invoices-dark.png">
  <img alt="Billing, Customer invoices of a fictional customer: an invoice that is part paid and overdue, a credit note, a paid and a cancelled invoice, the open amount per currency and a Download PDF button" src="images/customer-invoices-light.png">
</picture>

The list shows the open amount separately for each currency. An empty list means
the service confirmed there are no invoices. A failed read shows the last good
read time when available and leaves amounts unknown. STYRIMP keeps a successful
result in memory for up to 30 seconds. The last good time is also in memory.
Changing settings or links clears both. No invoices or PDFs are saved to disk.
A download checks the current link, list and document version again and records
an audit event before sending the attachment. To match an `accounting.download`
event, select the same STYRIMP customer and document version. Hash the exact
document `id` from the invoice response as UTF-8, without URL encoding or a
trailing newline. Compare the lowercase SHA-256 hex digest with
`documentIdSha256`. For example, run `printf '%s' "$id" | sha256sum` locally.

## Building a bridge

The example server is fictional. Tests use synthetic data, PostgreSQL and a
local HTTP handler. No live accounting system, vendor integration or real
credential has been tested.

Serve the paths at one HTTPS origin with bearer authentication. Avoid redirects and cookies.
Use the exact linked customer number, including leading zeros. Never infer a customer
from a name or email. Encode each identifier as one path segment.

1. Return interface version 1, the source name and its IANA time zone from `/v1/info`.
   Due dates follow that calendar. Limit the source name to 200 characters
   and the displayed invoice number to 128. Neither may contain control characters.
2. Start invoices at page 1 without a cursor. Keep the UTC `readAt` observation time
   fixed across pages. Return each ID once. Change its version whenever the invoice
   or PDF changes. For each nonfinal page send `"end": false` and a fresh opaque
   `nextCursor`. Finish with `"end": true, "nextCursor": null`, even for an empty list.
   Stay within 100 pages and 5,000 invoices in total.
3. Return a separate UTC observation time and one explicit open balance per currency.
   Send all amounts as decimal strings such as `"12.50"` or `"-3.015"`. Include a
   decimal point, up to 18 digits before it and 1–10 after it. Only report zero
   when the source confirms it. An invoice's `total` must be zero or
   positive. Its `open` amount is negative only if it was overpaid. For credit notes both
   must be zero or negative. A balance can have either sign
   and may include payments on account.
4. Serve a complete `application/pdf` up to 10 MiB only if the customer, ID and
   requested version still match. Echo those values in the three required response
   headers. Percent-encode the customer and ID as in the path, using uppercase hex
   and leaving only letters, digits and `-._~` unescaped. Ignore any suggested filename
   from the source.

Observation times must be no more than 15 minutes old. STYRIMP allows up to
60 seconds of clock skew ahead and records the earliest of both observations
and its current time. A read has 60 seconds in total, including all pages,
balances and any PDF. Each response has a 10-second limit and each JSON body
a 2 MiB limit.
Return an error for missing or uncertain data. For temporary limits send
`Retry-After` with HTTP 429 or 503. STYRIMP caps the pause at 15 minutes.
Saving settings or changing a link cancels pending reads and clears the pause.
The one-minute connection check limit still applies. An incomplete, stale or inconsistent read
leaves only the last successful read time available. No partial totals are shown.
