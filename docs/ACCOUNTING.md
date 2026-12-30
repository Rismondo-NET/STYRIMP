# Building a read-only accounting bridge

**STYRIMP cannot connect yet.** The [OpenAPI contract](accounting-interface.openapi.yaml)
uses a fictional server. These four GET operations cover customer invoices and credit
notes. Microsoft partner invoices stay separate. There are no payment or write operations.

Serve the paths at one HTTPS origin with bearer authentication. Avoid redirects and cookies.
Use the exact linked customer number, including leading zeros. Never infer a customer
from a name or email. Encode each identifier as one path segment.

1. Return interface version 1, the source name and its IANA time zone from `/v1/info`.
   Due dates follow that calendar.
2. Start invoices at page 1 without a cursor. Keep the UTC `readAt` observation time
   fixed across pages. Return each ID once. Change its version whenever the invoice
   or PDF changes. For each nonfinal page send `"end": false` and a fresh opaque
   `nextCursor`. Finish with `"end": true, "nextCursor": null`, even for an empty list.
   Stay within 100 pages and 5,000 invoices in total.
3. Return a separate UTC observation time and one explicit open balance per currency.
   Send all amounts as decimal strings such as `"12.50"` or `"-3.015"`. Include a
   decimal point, up to 18 digits before it and 1–10 after it. Only report zero
   when the source confirms it.
4. Serve a complete `application/pdf` up to 10 MiB only if the customer, ID and
   requested version still match. Echo those values in the three required response
   headers. Percent-encode the customer and ID as in the path, using uppercase hex
   and leaving only letters, digits and `-._~` unescaped. Ignore any suggested filename
   from the source.

Each response has a 10-second deadline. JSON bodies are limited to 2 MiB each.
Return an error for missing or uncertain data. For temporary limits send
`Retry-After` with HTTP 429 or 503. An incomplete, stale or inconsistent read
leaves only the last successful read time available. No partial totals are shown.
