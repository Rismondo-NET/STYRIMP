# API

API contracts, route naming, and current Wave 1 reality.
Read this before changing controllers, DTOs, or frontend API calls.

---

## Rules

- Public production routes use `/api/v1/`
- Any active non-v1 route must be treated as legacy or internal and documented explicitly
- Route segments use `kebab-case`
- JSON properties use `camelCase`
- Response timestamps use ISO 8601 UTC
- User-facing errors must be plain language and safe to show in the UI
- Never expose stack traces, raw provider payloads, or `provider_error_raw`
- Customer routes enforce customer scope on every request
- Partner routes require `Partner.Admin`. `Partner.DeviceOperator` works on devices only: the Autopilot device
  routes, the customer list (without license fields), the manual device sync, and the device part of alerts and
  activity. Every other route answers 403 for this role, also with a customer ID. A new route starts closed.

### API versioning

- `/api/v1/` is the public contract
- Breaking changes go into `/api/v2/`, not in-place changes to v1
- A small number of active routes still exist outside `/api/v1/`; those are legacy or internal only

---

## Customer portal sign-in

The following administration routes are always available to exact `Partner.Admin` only. Responses are private.
The common prefix is `/api/v1/admin/customer-sign-in`.

- GET returns `configured`, total `pending`, `newGuests` (always false), `paused` (a recovery pause or review affects at least one
  customer or all new ones) and `customers` with `id`, `name`, `status`, `enabled`, `paused`,
  `approved`, `pending`, `guests` (total guest accounts), `suspendedGuests` (included in that total) and nullable `oldestPendingAt`. Optional `clientId` and `appProblem` describe the customer app. Problems are `storage` (no app and no encrypted storage), `missing` or `unreadable`, otherwise null. An installation app can be configured even without encrypted storage.
  All counts, request lists, pending dates and activity include only accounts whose tenant ID matches the customer's by GUID value, so totals and lists agree. The server checks the same approved count again before applying the change.

  Each customer can include `hasCustomerAccounts` (at least one approved identity with matching tenant), `hasGuestAccounts` (at least one unsuspended guest with matching home tenant), nullable `lastSignInSeen` (latest customer sign-in attempt including requests) and `lastRequestSeen` (latest request with a successful creation audit event). Both times require the customer and tenant to match. Neither identifies the app, proves portal access or verifies administrator consent.
  For administrators, `formerGuestsOnly` flags active customers with unsuspended former guest records and no usable organisation sign-in (app missing, sign-in off or no approved person). Other viewers get false. Both attention routes supply `oldestPendingAt` and optional `signInUnavailable` (active customer with sign-in enabled and no readable app) per customer to administrators. Other viewers get null and false respectively.
- POST `/{customerId}` with `expectedEnabled`, the opposite `enabled` and `expectedApproved` (required to turn sign-in off)
  from the confirmation returns 204. Stale values or enabling without an app, during suspension or
  during a recovery pause return 409. Disabling preserves decisions and guest blocks.
- POST `/new-guests` is retired. Exact partner administrators receive 410. No setting changes.
- GET `/requests` accepts optional `customerId`, `id`, `search` (up to 256 characters) and `state`
  (an exact identity status or `Closed` for Rejected and Revoked). Returns `counts` by status before
  filtering by state (absent means zero), `more` and up to 50 `items` in descending request time
  and ID order. Pass the last item's UTC `requestedAt` and `id` as `before` and `beforeId` for the
  next page. Each item adds `customerId`, `customer` (name), `tenantId`, `wasGuest` and `revision`
  to the per-customer identity fields below.
- GET `/guests` accepts optional `customerId`, `search` (up to 256 characters across name, email, object ID and customer),
  `state` (`all`, `active` or `suspended`), `sort` (`displayName`, `customer`, `email`, `entraOid` or `state`),
  `direction` (`asc` or `desc`) and `cursor`. Defaults are all guests by display name ascending.
  Invalid or repeated filters (including an empty or invalid customer ID), unknown query parameters,
  searches over 256 characters and expired or mismatched cursors return 400. A signed-in user without `Partner.Admin` receives 403.
  Returns up to 50 `items`, the filtered `total`, `counts` for all three states before the state filter,
  and `nextCursor` (null at the end). Keep the same filters and order for the next page.
  Each item has `id`, `customerId`, `customer`, `customerStatus`, `paused`, `displayName`, `email`, `entraOid`
  and nullable UTC `suspendedAt`. Active describes the former suspension state only. No guest has access.
- POST `/{customerId}/guests/{userId}` is retired. Exact partner administrators receive 410. No suspension changes.
- GET `/{customerId}/guests` lists unlinked former records belonging to that customer and home tenant. Optional `identityId` includes a record returned before upgrade for this same identity. Each record comes
  with `id`, `displayName`, `email`, `entraOid` and nullable `suspendedAt`. Email does not establish a match.
  Only an explicit `guestId` can continue an existing record. A different customer or home tenant, a link to another person or a suspension returns 409. Approve without the suspended record.

The following customer and per-customer identity routes return 404 without a complete STYRIMP - Customer Portal registration.
Each request uses the saved pair or, if absent, the installation pair. An unreadable customer file
disables this sign-in. Changing or removing the app ID invalidates tokens for the old ID immediately.
STYRIMP - Customer Portal must be distinct from STYRIMP - MSP. Only a signed v2 delegated access token for this
app, called by this same app, with `access_as_user`, tenant membership and MFA evidence can request access.
The API checks the tenant issuer and signing key. Staff use a separate sign-in.
Only their scheme can call `/api/auth/sync-login`. Customer tokens cannot open either administration area.

The web service enables its internal `/api/customer-auth` routes only with a customer client ID and secret.
They serve CSRF, sign-in, sign-out and the `/api/customer-auth/callback/customer` callback.
The web server calls the status routes below directly. Its general browser proxy does not expose them.

- `GET /api/v1/customer-sign-in` checks access without saving anything.
- `POST /api/v1/customer-sign-in` takes no body. It requests access or refreshes the last sign-in time.
  The API allows 10 attempts per person and 300 per tenant each UTC minute and process. A 429 means to try
  again next minute. STYRIMP saves a new pending request, its audit event and any queued mail in one
  transaction. The first ten access notification batches per customer in a rolling 24 hours each
  queue one message per enabled partner recipient under **Settings > Notifications**. Further
  requests still appear for review. The audit field `notificationCount` counts queued recipients,
  including zero when disabled or capped. Repeated sign-ins and reopening an existing request do
  not queue more mail. After commit, the worker sends the customer name, directory display name
  (up to 80 characters) and a link to Access requests. Delivery failure leaves the request pending.
- Both require the customer scheme and return `{ status, message }`. Status is `pending`, `approved` or
  `refused`. Only approved or suspended identities in a matching tenant may receive an optional
  `reason` on refusal (`person_suspended`, `organisation_suspended` or `recovery_hold`).
  Unknown tenants, unknown people and revoked accounts receive the same neutral refusal. Missing MFA
  evidence returns 401 with `code` set to `mfa_required` and a sign-in instruction.
- Only an approved person of an active customer with sign-in enabled and no access hold can open the
  customer routes, profile, modules and alert preferences. Role and module changes apply on the next request.

On first approval, a single valid mailbox from the request’s `email` claim becomes the contact
address for request updates. This also applies when explicitly linking a guest. Without a usable
claim the guest keeps their address at linking. At each subsequent approved sign-in, a valid claim
updates the person's contact address and a missing or invalid claim clears it. Pending and suspended
sign-ins leave it unchanged. Reapproval preserves the current contact address. Email never determines identity, linking or permissions.

Only `Partner.Admin` can use `/api/v1/admin/customers/{customerId}/identities`.
GET returns an array of `id`, `userId`, `objectId`, `displayName`, `email`, `status`, `role`, `requestedAt`,
`lastSignInAt`, `decidedAt`, `guestBlocked`, `mayRequestChanges` and `revision`. POST to `/{identityId}/{action}` under this path with
`expectedState` copied from the list. Include optional `expectedRevision` from the cross-customer list
to reject intervening decisions even when the status stayed the same. It is required together with `mayRequestChanges`, see [Change requests](#change-requests). Success returns 204. Invalid input returns 400 and a stale or
unavailable change returns 409. Reload the list before trying again.

| Action | Expected state | Additional fields |
| --- | --- | --- |
| `approve` | Pending | `role`, optional `guestId` of an existing user of this customer, optional `mayRequestChanges` |
| `reject` | Pending | |
| `change-role` | Approved | `role`, optional `mayRequestChanges` |
| `suspend` | Approved | |
| `reactivate` | Suspended | |
| `revoke` | Approved or Suspended | |
| `allow-request` | Rejected or Revoked | |
| `return-to-guest` | Retired | 410 after the same administrator check, even without the portal app |

The existing customer detail and role routes use the approved sign-in role for these people. A role
change there expects Approved. A role change for a former guest without a customer identity returns 409. Former guests receive no portal mail and cannot be assigned work. Their history, requests and audit entries remain available.

## Request context and role model

- STYRIMP - MSP accepts only staff. On sign-in and every request the validated access token must carry the configured partner tenant in `tid`, a matching home tenant, and an exact `Partner.Admin` or `Partner.DeviceOperator` role. Missing configuration, a guest, an unknown membership or a blocked former key is refused. A stale customer link blocks requests until a fresh eligible staff sign-in.
- Staff access requires exactly one nonzero directory object ID (`oid` or its mapped claim). Missing, malformed or repeated IDs return 401. On sign-in, if that ID has no record in the partner tenant, the API can update a staff record keyed by the same validated token’s app-specific `sub`. The user ID stays the same and `user.updated` records `directoryKeyAdopted: true`. An existing directory record takes precedence. A subject that looks like a GUID could belong to another directory account and is never adopted. Existing sessions can read an eligible old staff profile without changing it. The API returns the directory ID and the original user ID. Only a fresh staff callback may clear a stale customer link during adoption. The API never combines records or adopts a linked customer identity, retired guest, suspended or foreign record. A subject alone grants no access.
- Membership requires exactly one `acct` value of `0`. A repeated `idp`, a foreign tenant in `idp` or a non-URL provider disqualifies the token even with `acct=0`. The web server checks the access token at the staff callback, on cookie reuse and on renewal. The API independently checks the validated token. No saved session, restore or upgrade marker grants an exception.
- Only a new staff OIDC callback can remove a stale customer link. The web server marks that internal sync request with `X-STYRIMP-Staff-Callback: 1`. The browser proxy does not forward the header. The API also requires a single `iat` within the last ten minutes, with up to five minutes of clock difference. Revisiting `/signed-in` or renewing a session cannot remove a link. Restricted accounts and approved customer links remain protected.
- A staff access refusal logs the reason category only. It creates no user or audit entry.
- STYRIMP - Customer Portal uses the approved database role on each request. Sign-in never provisions an organisation. Add customers through the console first.
- A customer role opens only its own areas, and only the modules enabled for its customer:

| Role | Opens | May change |
| --- | --- | --- |
| `Customer.Viewer` | Devices, Licenses with prices, Azure, Orders | Nothing |
| `Customer.DeviceOperator` | Devices | Upload, move and remove Autopilot devices |
| `Customer.LicenseManager` | Licenses with prices, Azure, Orders | Submit license and Azure requests |
| `Customer.BillingReader` | Billing | Nothing |
| `Customer.Admin` | All of the above and Portal modules | All of the above and portal module choices |

- The request middleware checks this against the module of the route (`CustomerRoles.CanView`): 403 when the role does not include it or the module is off. The role is checked first, so a role never learns whether another area is on. The change requests area separately requires the database grant described below. `/api/v1/modules` reports a module as enabled only when both allow it. Overview, alerts and Activity answer every role but contain only its areas. `/api/v1/me` keeps every field, with neutral values for license sync and commerce mode (`false`, `null`, `view_only`) outside the caller's areas
- Staff can hold several Entra roles and get the areas of all of them. Their sign-in is refused if a role is unknown. A customer signing in with their own organisation has one role assigned in STYRIMP.
- The backend resolves the authenticated request context once per request
- User identity is keyed by `(entra_oid, home_tenant_id)`, never `oid` alone
- Staff login sync refreshes the separate contact address from the token's `email` claim (including its mapped form). Missing, blank or unsafe values clear the address. It has no role in identity, customer matching, access or scope. The existing `email` field still prefers the sign-in name.
- Customer suspension is enforced on every authenticated request, not only at login
- Partner Center calls always use the credentials of STYRIMP - Partner Center, never the customer bearer token

Request context carries:
- `userId`
- `customerId`
- `roles`

---

## Change requests

The module key is `change-requests`. Partner administrators must enable it per customer.
The customer can disable the module through the existing module preferences. Only a
customer-tenant sign-in with an approved customer role and the additional
`Customer.ChangeRequester` permission can open the customer routes. Guests, staff and
role claims cannot supply that permission. The role list is unchanged. GET `/api/v1/me`
adds `mayRequestChanges` (boolean grant) and GET `/api/v1/modules` reports effective access
in the module's `enabled` field. Customer state, suspension and access recovery take precedence.

Both identity lists return `mayRequestChanges` and `revision`. Only exact `Partner.Admin`
can set the flag via the existing `approve` or `change-role` action. Send
`{"expectedState":"Approved","expectedRevision":"<revision>","role":"Customer.Viewer","mayRequestChanges":true}`
to `change-role`, copying the current revision and role. Use `false` to remove it.
For approval use `Pending` and copy the revision (normally `initial`). An explicit flag requires
a revision. Treat it as opaque. It includes the current grant so a recovery or legacy
revocation invalidates stale grants without changing the last staff decision time (`decidedAt`).
Omission preserves a grant on role change and defaults to false on approval.
Suspension prevents use, revocation clears the flag. Changes apply on the next request.

### Submit and review

All paths below start with `/api/v1`. Let `C` mean `/customers/{customerId}/change-requests`
and `A` mean `/admin/customers/{customerId}/change-requests/{id}`. All identifiers except
product IDs are UUIDs. Timestamps are ISO 8601 UTC. No operation contacts Microsoft or sends mail.

- GET `C/products` returns an array of `{productId,productTitle,ownedSeats,syncedAt}` from this
  customer's active, non-metered seat subscriptions. The ID is the product-qualified SKU string.
  Supply it unchanged. Owned seats are summed across terms using the oldest contributing sync
  timestamp. Unidentified products and unknown or zero totals are omitted. Free seats are unknown.
- POST `C` requires `clientKey` (a new nonzero UUID), `kind` and `subjectAddress`. Optional
  `note` is plain text up to 500 characters. Never send passwords. The table specifies every
  other required field. Omit unused fields or send null. No extra properties are accepted.
  Success returns 200 with `{"id":"<uuid>","status":"pending"}`. An identical retry by the same
  person returns that ID and its current status, even after closure. Changed inputs, another author,
  a deleted key or an open request for the same target and action pair return 409.
  Each customer can have 100 open requests (pending and approved combined). At the limit
  new submissions return 409. Identical retries still return the existing request.
- POST `C/{id}/withdraw` has no body. Only the author can withdraw a pending request.
- GET `A/preview` reads saved details for pending and approved requests. It requires exact
  `Partner.Admin` and returns `Cache-Control: no-store`. The server looks up both IDs together.
  An unknown or suspended customer returns 403, a missing or mismatched request 404, a closed
  request 409 and any other kind than the two below 400. Nothing is saved.
  - `assign_license` returns `{inventory,purchasedSeats,syncedAt}`. Only `current` includes the
    purchased quantity and UTC inventory time. Every contributing subscription must match
    the last successful sync, at most 48 hours old. `missing` (no usable count or sync),
    `stale` (old or inconsistent inventory) and `failed` (last sync failed) return null for
    both fields. The quantity says nothing about free seats.
  - `disable_user` returns `{matchesAuthor,administrator}`. The boolean reports an address
    match with the author. A match with an approved STYRIMP customer administrator gives
    `last` for the only approved administrator or `oneOfMany` otherwise. Without a match
    `administrator` is null. Comparisons use this customer's saved identity, contact and user
    email addresses, ignoring case and surrounding whitespace. If all three are absent or
    blank for the author, the response adds `authorAddressMissing: true`. If this applies to
    any approved administrator, it adds `administratorAddressMissing: true`. Both flags are
    optional and can appear alongside a match. The comparison never establishes identity
    or proves that blocking sign-in is safe.
- POST `A/decision` takes `{"action":"approve","expectedStatus":"pending"}` or
  `{"action":"reject","expectedStatus":"pending","reason":"..."}`
  for pending requests. A partner administrator can also reject an approved request when
  it cannot be fulfilled, sending `expectedStatus` of `approved`. Copy the displayed status.
  Missing or invalid status returns 400. A changed status returns 409. Rejection requires a nonblank reason up to 500 characters, records
  the latest decision and frees the target. The original approval remains in the audit history.
- POST `A/complete` takes `{"confirmed":["tenant","...", "verified"]}` for approved requests.
  Supply exactly the distinct codes from that item's checklist, in any order. The audit event
  stores the confirmed codes. Staff must verify the facts manually.
- DELETE `A` has no body and accepts only pending, rejected or cancelled requests.
  Withdraw, decision, completion and deletion return 204. All admin routes require exact
  `Partner.Admin` and an active customer for the target request. They remain available to staff
  when the portal module is off. Invalid fields or incomplete checks return 400, denied access
  403, missing requests for an active customer 404 and state conflicts 409.
  Admin writes for an unknown or suspended customer return 403. Filtering the admin
  list by either returns an empty page with zero counts (200). Application errors carry `{message}`.

| Kind | Subject address | Additional required fields |
| --- | --- | --- |
| `assign_license`, `remove_license` | User | `productId` from products |
| `create_user`, `create_shared_mailbox` | New address | `subjectName` |
| `disable_user`, `enable_user` | User | None |
| `add_mailbox_member`, `remove_mailbox_member` | Delegate | `containerAddress` of shared mailbox |
| `create_distribution_group` | Initial owner | New `containerAddress` and `containerName` |
| `add_group_member`, `remove_group_member`, `add_group_owner`, `remove_group_owner` | Member or owner | `containerAddress` of distribution group |

Names are nonblank and at most 120 characters. Names reject Unicode control and format
characters. Notes and reasons reject bidirectional controls and control characters except
carriage return, line feed and tab. Addresses are trimmed and stored in lowercase.
The local part permits ASCII letters, digits, dot, hyphen and underscore up to 64 characters.
No leading, trailing or consecutive dots. Use a dotted domain up to 48 characters. New addresses
cannot use admin, administrator, postmaster, abuse, hostmaster, webmaster or root. The subject
and container must differ. All creation kinds compete for the same new address.

### List responses

GET `C` lists the customer's requests across authors. GET `/admin/change-requests` lists active
customers and accepts optional `customerId`. Both accept optional `search` (up to 256 characters
across customer name, addresses, names and product title), exact `kind`, exact `status` and
opaque `cursor`. Valid statuses are `pending`, `approved`, `completed`, `rejected` and
`cancelled` (withdrawn). Results are newest first by creation time then ID descending.
Return shape is `{items,counts,nextCursor}`, up to 50 items. On every page, `counts` contains
integer totals for `all`, `pending`, `approved`, `completed`, `rejected` and `cancelled`, including
zeros. Counts use the same customer scope, search and kind before applying status or cursor.
A null cursor ends the list.
Keep the filters and scope unchanged for the next page. Restart on an invalid cursor (400).

Each item contains the following fields. A question mark denotes a nullable value.

```text
id, customerId, customerName, createdByUserId, createdByName?, kind, status,
subjectAddress, subjectName?, containerAddress?, containerName?, productId?, productTitle?,
note?, decidedBy?, decidedByName?, decidedAt?, reason?, completedBy?, completedByName?, completedAt?, confirmed,
createdAt, updatedAt, checklist
```

Only admin items include the optional boolean `authorCanRequest`. It reflects current customer
access, role, grant, module and recovery state. False warns staff to verify the request with
the customer before approval. It does not prevent approval.

`decidedBy` and `completedBy` are staff user IDs. Names are current display names or null if
unavailable. The creator must belong to the request’s customer. Only partner administrators
see staff names. Customer responses always return null for `decidedByName` and `completedByName`.
`confirmed` is a string array, empty until
completion. `checklist` is an array of `{code,label}` strings for the kind. Display each label
and submit its code. The product title is copied from inventory at submission.

### Storage and rollback

`change_requests` belongs to the customer and cascades on customer deletion. A customer/key
unique index guards retries. A partial unique index on the customer and computed target covers
pending and approved requests. The grant is a default-false flag on `customer_identities`.
Recovery reviews include the flag. The access record omits false, so old records still verify.
An older server rejects a record containing a true grant as unreadable and pauses customer access.
Every pause of customer access clears all grants, whatever its reason: a restore, a mismatch or an
administrator. Staff can give them again after access opens. The record never returns a grant. The recovery audit detail includes `changeGrantsCleared`,
the number of grants removed during that run. A database trigger clears the grant outside
approved and suspended states, including when an older server revokes access.
Remove all grants and close open requests before downgrading.
The down migration refuses otherwise and drops closed request history if allowed to proceed.
Versions before 0.4.18 do not read the new table.

## Customer portal modules

`GET` and `PUT /api/v1/customers/{customerId}/modules` require authentication, an active customer,
customer scope and the exact `Customer.Admin` role for that organisation. Other customers, other roles
and partner staff receive 403. No module is required, so `/settings/modules` works with every switch off.
Both responses use `Cache-Control: no-store`. The console checks the origin on PUT.

- GET returns only the modules the partner permits, for example `[{"key":"licenses","enabled":false}]`.
- PUT requires the original GET result and the complete new selection, for example
  `{"original":[{"key":"licenses","enabled":false}],"enabledModules":["licenses"]}`.
  An empty `enabledModules` array turns everything off. Use the keys returned by GET (`autopilot`, `licenses`, `azure`,
  `costs`, `azure-costs`, `invoices`, `prices`, `change-requests`). Unknown or unpermitted keys return 400 without changes.
  Under a row lock the API checks active status again (403 for suspension), then compares the
  original keys and switches with current settings. A difference returns 409 and changes nothing.
  Reload the page before editing again. Success returns the updated GET representation.
  A change records `customer.disabled_modules.changed` with the disabled keys before and after.
  Saving an unchanged selection creates no event.

On every customer request the API subtracts the disabled keys from the partner’s permitted list
before applying role restrictions. Withdrawing permission retains the choice for a later grant.
Partner customer summaries may include `disabledModules`, limited to currently permitted keys.
Partner administrators change `allowedModules` through
`PATCH /api/admin/customers/{customerId}/modules`. Optional `originalAllowedModules` guards
against stale edits. A different set under the row lock returns 409 without changing access. Portal choices leave
partner access, integration reads, device jobs, automatic syncs and subscriptions unchanged.
People still receive decision emails for commerce requests they submitted. Microsoft 365 change requests send no mail.

## Customer service report

`GET /api/v1/admin/customers/{customerId}/service-report?month=YYYY-MM` requires exact
`Partner.Admin` and an active customer. Read-only, `Cache-Control: no-store`. One Vienna
calendar month up to the current month is required (400 for invalid input, 403 for denied
access or suspension, 404 for an unknown customer, 503 if stored data cannot be read).
No sync, document storage or mail. The console offers the latest 24 months.

The result contains `customer` (display name), `month`, `asOf` (UTC) and the nullable sections
below. A section outside the customer’s effective modules is null. Unknown numbers and dates
are null. All reads use one database snapshot.

- `seats` (licenses) has `beforeAt`, `readAt`, `beforeUnreadable`, `unreadable` and `items`
  of `name`, `before`, `after`, `change`. As in Compare monthly seats, each row compares a
  product across the last saved readings of the previous and selected months. Replacing
  a subscription for the same product does not create an extra change. Missing or unreadable
  readings leave the corresponding quantity and net change unknown. An unreadable reading
  sets the matching flag and leaves the other sections available.
- `licenses` (licenses or costs) has `readAt`, `syncFailed`, `stale`, `showPrices`, `listMonth` and
  `items` of `name`, `quantity`, `cycle`, `renewal`, `renewalUnknown`, `termEnd`, `noEndDate`,
  `autoRenew`, `currency`, `sellingPrice`. These are the latest active non-Azure subscriptions.
  Only future or current term dates with auto-renew on appear in `renewal`. Only `costs`
  enables current estimated totals per subscription and billing cycle before tax, currency
  and list month. The store’s `prices` switch alone does not.
- `requests` lists `createdAt`, `kind`, current `outcome` and nullable `product`, `quantity`,
  `seatDelta`, `renewalDate` and `completedAt` for saved requests opened that month in enabled
  areas (`licenses`, `azure`, `change-requests`). The latest decision distinguishes **Could not
  complete** from **Rejected**. A change marked complete at renewal shows **Scheduled**
  through the renewal date in Vienna, then **Was scheduled for DD.MM.YYYY**. Neither label
  confirms that Microsoft applied the change. For immediate changes `completedAt` records
  completion in STYRIMP. No free-text notes or people are included.
- `devices` (autopilot) has the latest `readAt`, `count`, `syncFailed`, `stale`, `incomplete` and
  monthly `changes` of `kind`, `count` and `incomplete`. Each count includes confirmed registrations,
  moves or removals, including successes within partly failed batches. Unconfirmed or unreadable
  results set `incomplete` on the affected action and the section. In that case, display a positive
  count as partial and zero confirmed as **Unknown**. These events cannot establish historical
  device counts. Both inventories set `stale` for a missing read, a future read or a read older
  than 48 hours.
- `azure` (azure-costs) has `readAt`, `dataThrough`, `currency` and estimated `amount` before tax
  for this customer’s billed usage that month, excluding reservations and savings plans.
  Without a billed snapshot containing this customer, all four are null. Current provisional
  exports never supply a billed amount. With a snapshot, `stale` follows the Azure costs page.

The optional **Prepared by** text stays in the browser and is never part of this API.

## Provider error handling

Every provider failure stores two distinct fields:

- `user_error_reason`: plain language, safe for UI
- `provider_error_raw`: full provider payload, internal only

Never return `provider_error_raw` in any API response.

HTTP mapping rules for the Partner Center Device Group surface:
- `400`: validation or provider payload issue, plain-language message only
- `404`: local customer, Device Group, or device not found per route semantics
- `409`: provider conflict when returned by Partner Center
- `429`: provider throttling, honor `Retry-After`
- `502`: Partner Center authorization or upstream provider failure

Partner Center throttling for a request from a person (any route that reads Partner Center while a person waits, including
sign-in and adding a customer):
- All pauses of one request together, retries and further pages included, take at most 10 seconds. The reads end after
  four minutes at the latest, and a request that waits for the shared customer list read counts that wait. The request
  also ends when the client closes the connection. A shared read continues, because others may wait for it. A manual
  sync that waits for another read of the same customer counts that wait as well.
- Partner Center answering `503` with a usable `Retry-After` counts as throttling, also at the sign-in endpoint. A `503`
  without one stays a provider failure (`502`).
- A pause that does not fit into what is left is not waited for. The request answers at once with `429`, a `Retry-After` of
  whole seconds and a message such as `Partner Center is busy. Try again in about 2 minutes.` The message names the wait, never a clock time.
- `Retry-After` is always a number of seconds from 1 to 86400. A missing, invalid or past value from Microsoft gives 60,
  a larger one 86400. The provider's own text is never passed on.
- A request sends nothing to Partner Center before a time that Microsoft named earlier in the same request.
- Exception: the device list of a customer (`.../devices/autopilot/devices`) reads each Device Group on its own and answers
  `200` with the last synced devices of a Device Group that was throttled (see Partial results below), not `429`.
- Changes are never retried. Background jobs, automatic reads and device operations keep their own budgets.
- Routes that answered `500` or `502` for such a throttle now answer `429`: `POST /api/auth/sync-login`,
  `POST /api/v1/admin/customers/verify`, `POST /api/admin/customers`, the Device Group reads of a customer, the
  rename readiness reads, `POST /api/admin/customers/{id}/autopilot-partner-center-sync/run` and the license catalog reads.
  Routes that already answered `429` keep their error shape and now send the normalised `Retry-After` and message.

---

## Current Wave 1 Autopilot CSV contract

Template download route:

- `GET /api/v1/devices/autopilot/template`

Current template header:

```csv
Device Serial Number,Windows Product ID,Hardware Hash,Manufacturer name,Device model
```

Per-row supported identity modes:
- Hardware Hash only
- Windows Product ID only
- Device Serial Number + Manufacturer name + Device model

Parser precedence when multiple identity inputs are present:
1. Hardware Hash
2. Windows Product ID
3. Device Serial Number + Manufacturer name + Device model

Important CSV rules:
- Do not require Hardware Hash universally
- `Group Tag` is not part of the Partner Center registration identity set
- `Group Tag` is still accepted as an optional extra input column by the parser, but it is not part of row identity
- `Manufacturer name` and `Device model` must match OEM and Partner Center values exactly
- Friendly marketing names can fail even when auth and payload shape are correct
- Upload size limit is `10 MB`
- Maximum rows per upload or JSON create request is `5000`

The registration editor converts pasted cells and imported files to one UTF-8 comma-separated CSV
for either multipart route. The size limit applies to this file. It includes the optional `Group Tag`
column and all supplied identities. Serial numbers, product IDs, hashes and tags are trimmed by the
parser. Manufacturer and model retain their original spacing. Within a request only the highest-priority
identity is checked for duplicates. Product IDs ignore case, while hashes and serial tuples match exactly.

For CSV conflict details, `error.details[].rowNumber` counts logical records starting with header
record 1. The first submitted device is record 2. A quoted line break does not start another record.
The editor maps these numbers back to the draft, skipping unused editor rows. A provider refusal
without row details can apply to the entire request.

---

## Active versioned routes

### Authenticated user routes

| Method | Route | Purpose |
|--------|-------|---------|
| GET | `/api/v1/me` | Return authenticated user context from the access token. Optional `customer.disabledModules` lists services the organisation has turned off that the partner still permits and the role can view. It grants no access. |
| GET | `/api/v1/modules` | All modules with `enabled` for the authenticated user. `comingSoon` is kept for compatibility and is false for every built module |
| GET | `/api/v1/devices/autopilot/template` | Download the current Autopilot CSV template |
| POST | `/api/v1/customers/{customerId}/devices/autopilot/batches` | Create a local platform upload batch from a CSV |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/batches/{batchId}` | Return a local platform batch detail |
| GET | `/api/v1/customers/{customerId}/ping` | Customer-scope verification route used for live auth and scope proof |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/capabilities` | Return Partner Center Device Group capability flags for the current customer |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/device-groups` | List Partner Center Device Groups for the current customer |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/devices` | Flatten Partner Center-visible devices across all Device Groups for the current customer |
| POST | `/api/v1/customers/{customerId}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload` | Upload CSV devices into an existing Device Group |
| POST | `/api/v1/customers/{customerId}/devices/autopilot/device-groups` | Create a Device Group with at least one initial device |
| DELETE | `/api/v1/customers/{customerId}/devices/autopilot/device-groups/{deviceGroupId}/devices` | Remove up to 100 devices from a Device Group |
| POST | `/api/v1/customers/{customerId}/devices/autopilot/moves/preflight` | Check all selections and identify registrations that are not proven |
| POST | `/api/v1/customers/{customerId}/devices/autopilot/moves` | Start a background move of up to 100 devices |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/operations` | List recent moves and Partner Center uploads |
| GET | `/api/v1/customers/{customerId}/devices/autopilot/operations/{operationId}` | Read progress and individual device results |

Customer route rules:
- Authenticated user required
- Customer scope required on every route
- `autopilot` module entitlement required
- Write operations require `Customer.DeviceOperator`, `Customer.Admin` or a partner role

### Partner routes

| Method | Route | Purpose |
|--------|-------|---------|
| GET | `/api/v1/admin/customers/page` | Exact `Partner.Admin`, no-store. Local inventory with effective license and Azure markups. Returns up to 50 `items`, filtered `total`, `counts` by status before the status filter (empty key for all), unfiltered `customerCount` and nullable `nextCursor`. Each item also carries `tags`, the partner's own labels (alphabetical, up to 10). Optional `search` (literal name, tenant ID or tag, up to 256 characters), `status` (active, suspended), `ordering` (commerce mode), `module`, `sync` (failed, off), `tags` (JSON array of 1 to 5 tags, a customer with any of them matches, up to 2,048 characters), `untagged` (`true` adds customers without tags; combined with `tags` it matches either), `sort` (customer, tenant, status, access, ordering, devices, markup, azureMarkup, deviceSync, licenseSync), `direction` (asc, desc) and `cursor`. Defaults to customer name ascending. Unknown or repeated parameters, invalid filters or an expired or mismatched cursor return 400. |
| GET | `/api/v1/admin/customers/tags` | Exact `Partner.Admin`, no-store, no query string. Tags in use: `{ items: [{ name, customers }] }`, alphabetical, one spelling per tag. A tag leaves the list when no customer has it. |
| PUT | `/api/v1/admin/customers/{customerId}/tags` | Exact `Partner.Admin`. Body `{ tags, original }`. `tags` is the complete new list, `original` the list the editor opened with (required, 400 when missing). Up to 10 tags of 1 to 32 characters each. Spaces are trimmed and collapsed, control, format and unassigned characters are refused, duplicates are removed without regard to case, and a tag that exists on any customer in another spelling takes that spelling. A list that differs from `original` in the database changes nothing and returns 409 with `message` and the current `tags`. Unknown customer 404, invalid tag 400 with a plain message. Returns `{ id, tags }`. A change records `customer.tags.changed` with the added and removed tags (administrator audience); saving the same list records nothing. Customers never receive tags in any route, activity entry, webhook or export. |
| GET | `/api/v1/admin/customers/export` | Exact `Partner.Admin`, no-store. CSV of every customer matching the page filters (`search`, `status`, `ordering`, `sync`, `module`, `tags`, `untagged`) in name order. `columns` lists distinct keys, starting with `customer`, from `customer`, `status`, `access`, `devices`, `markup`, `azureMarkup`, `ordering`, `deviceSync`, `licenseSync`, `tenant` and `tags` (tags joined with `; `). Spreadsheet formula protection applies. Sort, direction and cursor are not allowed. Above 10,000 customers it returns 400 and asks for narrower filters. Records `customers.exported` with the columns, count, status and whether search or a tag filter was used (never the tag names). |
| GET | `/api/v1/admin/customers/selection` | Partner administrators and device operators. Returns `{ hasCustomers, customer }`. Omit `customerId` for the first customer by name then ID, use `none` for existence only, or a GUID to select that exact customer. Missing customers return null. Device operators receive only the device view. |
| GET | `/api/v1/admin/customers/picker` | Same roles. Up to 50 choices (`id`, `name`, `tenantId`, `status`) ordered by name then ID in `{ items, total, counts, nextCursor }`. Optional literal `search` by name or tenant ID (256 characters), `mode` (picker, or commands for words in the name), `cursor`. Invalid or repeated parameters and mismatched cursors return 400. |
| GET | `/api/v1/admin/customers/directory` | Exact `Partner.Admin`. All compact choices for certificate scopes and customer sign-in settings. |
| GET | `/api/v1/admin/customers/overview` | Exact `Partner.Admin`. Membership IDs grouped by status and service access, active count, sole active customer when applicable, registered device total and device sync failures for Overview. |
| GET | `/api/v1/admin/customers/{customerId}/pending-access` | Exact `Partner.Admin`. Customer ID, name, oldest pending access request time and optional `signInUnavailable`, or 404. |
| GET | `/api/v1/admin/billing/customers/{customerId}` | Exact `Partner.Admin`. One customer pricing row with the same fields as the pricing list, or 404. All these customer reads use no-store. |
| GET | `/api/v1/admin/customers/partner-center` | Exact `Partner.Admin`. Read-only, no-store. Returns `{ readAt, items }` with one row per Partner Center tenant. Each row has `tenantId`, nullable `name`, `domain`, `relationship`, local `customerId` and `status`, plus `possibleDuplicate` and nullable `duplicateReason`. A tenant with several partner records is one row with its first known name and domain and all relationships, separated by commas. Repeated tenant IDs and shared names (ignoring case and extra whitespace) are hints only. Successful provider reads are shared for one minute. Local matches use tenant ID alone and are refreshed on every request. Throttling returns 429 with a `Retry-After` of whole seconds and a message that names the wait, other provider failures or incomplete results return 502 with a message that the full customer list could not be read |
| GET | `/api/v1/admin/customers/partner-center/page` | Same access, errors and local matching. Returns up to 50 `items` (same fields plus `id` equal to `tenantId`), `total`, `counts`, `nextCursor`, `readAt`, full snapshot size `available` and `relationships`. Send the returned `readAt` when changing the query. A `cursor` also pins that snapshot. Snapshots last until 15 minutes after their last use on this API instance (at most 20), including when another administrator reloads. An invalid mark returns 400. An expired snapshot returns 410. Leave out `readAt` and `cursor` to start a new list. |
| POST | `/api/v1/admin/customers/verify` | Exact `Partner.Admin`. Given `tenantId`, check Partner Center and return only nullable `name`. No local customer is created. Invalid or unconfirmed IDs return 400, a throttled provider 429 with `Retry-After` and a message that names the wait (the customer was not created), another unavailable provider 502 |
| GET | `/api/v1/admin/customers/{customerId}/end-service` | Exact `Partner.Admin`. Local checks for one customer, including a suspended customer. See [End service](#end-service). |
| POST | `/api/v1/admin/customers/{customerId}/end-service/confirmation` | Exact `Partner.Admin`. Record or undo a manual review of one external step. |
| POST | `/api/v1/admin/customers/{customerId}/reactivate` | Exact `Partner.Admin`. Restore access, audit `customer.reactivated` and return the customer summary. Unknown ID returns 404 |
| GET | `/api/v1/admin/customers/{customerId}/devices/autopilot/capabilities` | Return Partner Center Device Group capability flags for a customer |
| GET | `/api/v1/admin/customers/{customerId}/devices/autopilot/device-groups` | List Partner Center Device Groups for a customer |
| GET | `/api/v1/admin/customers/{customerId}/devices/autopilot/devices` | Flatten Partner Center-visible devices across all Device Groups for a customer |
| POST | `/api/v1/admin/customers/{customerId}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload` | Upload CSV devices into an existing Device Group |
| POST | `/api/v1/admin/customers/{customerId}/devices/autopilot/device-groups` | Create a Device Group with at least one initial device |
| DELETE | `/api/v1/admin/customers/{customerId}/devices/autopilot/device-groups/{deviceGroupId}/devices` | Remove up to 100 devices from a Device Group |
| POST | `/api/v1/admin/customers/{customerId}/devices/autopilot/moves/preflight` | Check all selections and identify registrations that are not proven |
| POST | `/api/v1/admin/customers/{customerId}/devices/autopilot/moves` | Start a background move of up to 100 devices |
| GET | `/api/v1/admin/customers/{customerId}/devices/autopilot/operations` | List recent moves and Partner Center uploads |
| GET | `/api/v1/admin/customers/{customerId}/devices/autopilot/operations/{operationId}` | Read progress and individual device results |

Discovery pages accept `search` (name, domain or tenant ID, up to 256 characters), `status` (active or suspended),
`relationship` (one returned option), `view` (local, other, duplicates or empty for all), `sort` (customer, status,
relationship, duplicate, tenant or domain), `direction` (asc or desc), `readAt` and `cursor`. Counts include all
views after search and filters. Unknown, repeated or invalid parameters return 400.

Partner route rules:
- `Partner.Admin` or `Partner.DeviceOperator`
- Partner roles bypass customer scope checks, but the target customer is still resolved from the local `customers` table

Route notes:
- `customerId` in the route is the local platform `customers.id` UUID
- The backend resolves the Partner Center tenant and customer identifier internally
- Product Device Groups map to Partner Center `deviceBatches`
- Device Groups are not documented as Intune `groupTag` or Entra `OrderID`

---

### End service

Both routes use `Cache-Control: no-store`, return 403 without the exact administrator role and 404 for an unknown customer. If the customer record cannot be read or a confirmation cannot be saved, the route returns 503. Neither route contacts a provider, starts a sync or changes service status.

The GET returns `checkedAt` (UTC) and `customer` with `id`, `status`, `portalSignInEnabled`, `accessHold`, `allowedModules`, `licensesCommerceMode`, `licensesSyncEnabled`, `autopilotPartnerCenterSyncEnabled`, nullable `licensesLastSyncSuccessAt` and `licensesLastSyncStatus`, and `accountingLinked` (a customer number is saved). The following fields are read independently. A failed check returns null for that field. Counts refer to saved records even while access is suspended.

| Field | Meaning |
| --- | --- |
| `requests` | License and Azure orders. `waiting` and `approved` include renewals. `other` includes failed, in-progress and unrecognised states. Completed, rejected and withdrawn orders are excluded. |
| `changes`, `quotations` | Counts of pending or approved Microsoft 365 changes and of draft or unexpired sent or accepted quotations awaiting conversion. |
| `operations` | Device operations with `running` and `unknown` counts, including uploads, moves and removals. `unknown` includes failed moves whose device was not registered in any Device Group at the last check, failed restores and moves closed because their progress could not be read. |
| `devices` | Nullable `syncedAt` and `failedAt` for the device inventory. |
| `subscriptions` | `active` lists saved active names and UTC term ends as `{ name, commitmentEndAt }`. Null means unknown, year 9999 means no end date. `uncertain` counts missing states, records not seen in the last sync (except explicit `deleted` records) and `not_returned`. `current` is false with any uncertainty, a failed last attempt, a missing or future sync or a snapshot older than 48 hours. |
| `people` | Counts of `approved` and `pending` organisation accounts. Approval can outlast access. |
| `webhooks`, `credentials` | Enabled, unexpired webhooks and unrevoked, unexpired API credentials with customer read permissions. `dedicated` counts those for this customer alone. `shared` includes all-customer access and credentials covering this and other customers. |
| `azureCostMonths` | Number of distinct monthly Azure cost snapshots with rows for this customer. |
| `flytimp`, `invoices` | Whether a FLYTIMP link exists and the number of distinct complete Microsoft invoices with matched lines. No accounting documents or balances are fetched. |
| `confirmations` | Latest successful event per reviewed step, including undos, as `{ step, confirmed, revision, by, at }`. The revision is an audit event UUID. The staff display name can be null. After a successful `customer.reactivated` event, the checklist ignores earlier confirmations and undos for that customer and Activity keeps their history. |

POST takes `{ step, confirmed, revision }`. Use one of `subscriptions`, `azure`, `gdap`, `reseller`, `consent` or `guests`. Send `true` for a manual confirmation and `false` to undo it. Supply the latest revision, or null for a first confirmation. Invalid steps or missing decisions return 400. A stale revision or an already recorded state returns 409. Refresh before retrying. Success returns `{ step, confirmed }` and records `customer.end_service.confirmed` or `customer.end_service.undone` in the administrator audit history. These entries record staff decisions only. Suspension and reactivation use their existing routes and require no confirmations.

## Inventory refresh

- `POST /api/v1/customers/{customerId}/licenses/refresh` and `POST /api/v1/customers/{customerId}/devices/refresh` require authentication, customer scope and view access to `licenses` or `autopilot` respectively. The usual 403 applies before a customer can check a disabled module.
- `POST /api/v1/admin/customers/{customerId}/licenses/refresh` requires Partner.Admin. `POST /api/v1/admin/customers/{customerId}/devices/refresh` also accepts Partner.DeviceOperator.
- No body or options. HTTP 200 with `Cache-Control: no-store` returns `{ outcome, lastSyncedAt, retryAt }` with nullable UTC timestamps. `current` means the previous success is less than five minutes old for licenses or 15 minutes for devices. `synced` means a new inventory was saved. `disabled` means automatic sync or access is off. `waiting` gives the earliest retry after a failed attempt (five minutes) or Partner Center backoff. `failed` adds a safe `message` and keeps the previous inventory. Only a read can result in `synced` or `failed`.
- Concurrent automatic checks share a read per customer and inventory. At most two on-demand reads run in a process, next to one device job and one license job. Automatic reads and manual syncs of one customer and inventory run one after another, and the automatic read uses the result of the manual one. A Partner Center `Retry-After` on either inventory, including manual sync, pauses automatic reads of both for the requested time, 24 hours at most, or 30 seconds when a 429 names no time. The pause is checked before every request, so it also stops reads that are already running. The same check ends a read when the customer is suspended or the partner withdraws the module or disables automatic sync. Scheduled jobs process one customer at a time and skip successes younger than 30 minutes. One run waits five minutes in total for pauses to end, otherwise the next hourly run continues. Devices run on the hour UTC. The end-of-term read runs at minute 15 UTC, at most 50 subscriptions a run; a pause ends it and a later run continues. Completing a license request applies a server-side 30-second freshness limit for the follow-up read, which runs after the response. This never orders anything.
- `GET /api/v1/customers/{customerId}/devices/overview` requires the same device scope and returns only stored data with `totalCount`, `syncedAt`, `automatic` (whether automatic device sync is on) and `items` (group ID and name, upload and sync times, serial number, manufacturer, model and hash and product key presence flags). A null sync time means no confirmed inventory. The device list itself remains live.
- Automatic sync activity records `trigger` of `scheduled` or `view`, changes to inventory and transitions between success and failure. Repeated unchanged results appear at most once per 24 hours per customer and kind. Manual runs are always audited. Empty device inventories may show a success up to a day old.

## Activity

Both pages read local audit history. These GET requests neither write events nor call a provider.

- `GET /api/v1/customers/{customerId}/activity` requires authentication and customer scope. A customer user reads only the history of the enabled areas their role opens, including devices, licenses, Azure requests and published quotations. Turning off Azure also hides its past requests, including deleted ones. User accounts and roles are visible to `Customer.Admin`. Changes the partner makes to the account, modules, sync or request settings, markup and prices are never included. A suspension blocks the next request. Partner actors appear as **Your partner**. The actor filter searches this label too.
- `GET /api/v1/admin/activity` requires `Partner.Admin` or `Partner.DeviceOperator`. Omit `customerId` for all customers and partner-wide activity. `Partner.DeviceOperator` reads device events only. Only the exact `Partner.Admin` role can see credential and general settings events.

| Query parameter | Meaning |
| --- | --- |
| `customerId` | Partner route only. A local customer UUID |
| `area` | `customers`, `users`, `devices`, `licenses`, `billing`, `requests` (Change requests, exact `Partner.Admin` only), `settings` or `other` |
| `result` | `success`, `failure`, `partial`, `prepared`, `skipped`, `requested` (Started) or `unknown` |
| `actor` | Case-insensitive part of the visible name, up to 100 characters |
| `search` | Case-insensitive part of the visible actor or target, up to 100 characters |
| `from`, `to` | Inclusive start and exclusive end as UTC timestamps, for example `2026-03-29T22:00:00Z`. The browser converts inclusive Vienna calendar dates (DD.MM.YYYY) to these boundaries |
| `limit` | Default 50, range 1 to 100 |
| `cursor` | Pass the previous `nextCursor` unchanged with the same filters. Newest first by `created_at` and then `id`, both descending |

All filters are optional and combine before paging. Invalid filters, repeated values and malformed cursors return 400 with `code=INVALID_ACTIVITY_FILTER` and a plain-language `message`. Insufficient access returns 403.

Example customer response

```json
{
  "items": [{
    "id": "00000000-0000-0000-0000-000000000001",
    "createdAt": "2026-03-29T20:45:00+00:00",
    "actor": "Your partner",
    "area": "licenses",
    "message": "Recorded a license request.",
    "result": "success",
    "target": "Seat change",
    "destination": "orders"
  }],
  "nextCursor": null
}
```

`id` identifies the event. Partner responses also include `customerId` and `customerName` when available. `target` is a local device count, request description, affected customer user’s display name, reviewed End service step or null. Each visible request transition uses the local product or subscription name and seat count or change when available. Live requests include `requestId` for opening the matching order. After deletion the query projects only the allowed request fields from the deletion event and omits the ID. `destination` is a page key (`overview`, `devices`, `subscriptions`, `orders`, `settings`, `general`, `notifications`, `certificate`, `api`, `backups`, `updates`, `billing`, `region`, `priceLists`, `markup`) or null. Clients build links for the customer on that row and omit links to unavailable modules.

Messages and audiences are defined in `ActivityActions.cs`. Activity in both portals distinguishes a partner who could not complete an approved request from a rejection before approval. Unknown actions have a neutral partner-only description. The query never returns raw audit detail JSON, provider responses, decision notes or confirmation notes. Display names reflect current records. `failed` and `failure` both appear as `failure`. A successful submission records the request only. It does not confirm registration or a Microsoft purchase. A null `nextCursor` means the last page.

---

## Partner Center Device Group API behavior

### Capabilities response

Both customer and partner capability endpoints return:

```json
{
  "canReadDeviceGroups": true,
  "canReadDevices": true,
  "canUploadToExistingDeviceGroup": true,
  "canCreateDeviceGroup": true,
  "canRemoveDevices": true,
  "canMoveDevicesBetweenGroups": true,
  "canRenameDeviceGroup": false,
  "notes": [
    "Only the Partner Center-visible subset of Autopilot devices appears here.",
    "Creating a Device Group requires at least one valid device in the request. Empty Device Groups are not supported by Partner Center.",
    "Moving a device removes it and registers it again. Renaming Device Groups is turned off.",
    "Removing the last device can also remove the now-empty Device Group in Partner Center."
  ]
}
```

The example assumes device changes and the Hangfire server are enabled.
`canMoveDevicesBetweenGroups` requires both. Renaming and the old synchronous move remain disabled. `POST .../devices/autopilot/devices/move` and
`POST .../devices/autopilot/device-groups/{deviceGroupId}/rename` (customer and partner) answer 403 with the code
`DEVICE_TRANSFER_DISABLED` and send nothing to Partner Center.

Registering and removing devices is off unless the server setting `DEVICES_PROVIDER_WRITES_ENABLED` is `true`. While it is
off, `canUploadToExistingDeviceGroup`, `canCreateDeviceGroup` and `canRemoveDevices` are `false`, `notes` starts with the
reason, and the upload, create and remove routes (customer and partner) answer 403 with the code
`DEVICE_CHANGES_DISABLED`. Nothing is sent to Partner Center. With background jobs off, moves are also refused with `DEVICE_CHANGES_DISABLED` even when device writes are enabled.

### Read Device Groups

`GET /api/v1/.../devices/autopilot/device-groups`

Response shape:

```json
{
  "totalCount": 2,
  "items": [
    {
      "deviceGroupId": "HLDG",
      "deviceGroupName": "HLDG",
      "createdAt": "2026-04-18T10:12:00Z",
      "deviceCount": 14,
      "source": "partner_center"
    }
  ]
}
```

Notes:
- Discovery is batch-first: list Device Groups, then list devices per Device Group
- The backend follows Partner Center continuation paging internally
- Empty results are valid

### Read flattened devices

`GET /api/v1/.../devices/autopilot/devices?limit=50&cursor=...`

Response shape:

```json
{
  "deviceGroupCount": 2,
  "totalCount": 14,
  "items": [
    {
      "id": "partner-center-device-id",
      "serialNumber": "ABC123",
      "productKeyPresent": true,
      "hardwareHashPresent": false,
      "manufacturer": "Dell Inc.",
      "model": "Latitude 3540",
      "deviceGroupId": "HLDG",
      "deviceGroupName": "HLDG",
      "uploadedBy": "robin@example.com",
      "uploadedDate": "2026-04-18T10:12:00Z",
      "policyId": null,
      "profileId": null,
      "source": "partner_center",
      "snapshotSyncedAt": null
    }
  ],
  "nextCursor": "opaque-base64-cursor",
  "hasMore": true,
  "message": null,
  "unavailableDeviceGroups": []
}
```

Partial results:
- Devices are read per Device Group. When Partner Center does not return the devices of a Device Group (5xx, throttling, network failure, or timeout after retries), the route still returns `200`
- Devices of that Device Group come from the last Partner Center sync, excluding devices returned live in another Device Group; each carries `snapshotSyncedAt`. Live devices have `snapshotSyncedAt: null`
- `unavailableDeviceGroups` lists every such Device Group: `deviceGroupId`, `deviceGroupName`, `snapshotDeviceCount` and `snapshotSyncedAt` (oldest sync time used, `null` when no synced copy exists)
- `message` then explains which Device Groups are affected
- Authorization failures and failure to list Device Groups still return `502`. Request cancellation is propagated; it does not fall back to synced data.

Device field rules:
- `productKey` is not exposed in the public API
- `productKeyPresent` indicates whether Partner Center returned a product key value
- `hardwareHashPresent` indicates presence only
- `deviceGroupName` falls back to `deviceGroupId` when Partner Center does not provide a separate display name
- `source` is always `partner_center` on this route

Paging rules:
- `limit` default is `50`
- `limit` is clamped to `1..200`
- Device order is stable: `uploadedDate DESC`, then `deviceGroupId`, then `id`
- `cursor` is an opaque base64 token derived from that stable order
- Partner Center only returns complete Device Groups. The first page reads them once, and following pages with its `cursor` use the same read for up to two minutes. If the read has expired, belongs to another customer or was released after the last page, the route returns `409 DEVICE_LIST_EXPIRED`. Start again without a `cursor`.

### Upload devices to an existing Device Group

`POST /api/v1/.../devices/autopilot/device-groups/{deviceGroupId}/devices/upload`

Request:
- `multipart/form-data`
- CSV file field name: `file`
- Max file size: `10 MB`
- Max rows: `5000`

Behavior:
- Reuses the Session 07 CSV parser and Partner Center-compatible identity validation
- Uses current Partner Center discovery state as the membership source of truth before the provider write
- Rejects devices already present in the target Device Group with per-row conflict detail
- Rejects devices already present in another Device Group with the message `This device already exists in another Partner Center Device Group. Review the device before moving it.`
- Stores the raw upload in object storage and a local `autopilot_batches` record for tracking
- Creates local `autopilot_devices` rows for validation and provider result tracking
- Returns `202 Accepted` with tracking metadata when Partner Center responds asynchronously
- Returns `200 OK` with tracking metadata when Partner Center completes immediately
- Never exposes `provider_error_raw`

Accepted response shape:

```json
{
  "operationId": "guid",
  "localBatchId": "guid",
  "deviceGroupId": "HLDG",
  "deviceGroupName": "HLDG",
  "requestedCount": 1,
  "status": "accepted",
  "providerStatusCode": 202,
  "statusUrl": "https://...",
  "requestId": "...",
  "correlationId": "...",
  "retryAfter": "120",
  "message": "Partner Center accepted the request. Check recent operations for results."
}
```

Upload, group creation and removal require an active customer with Autopilot enabled on
both partner and customer routes. Otherwise they return 403 before writing to Partner Center.
A later suspension or module change does not prevent GET-only status checks for a previously
accepted upload. A changed provider identity still blocks polling.

Both upload and create return the local batch UUID as `operationId` on success. Read the result through
`operations/{operationId}`. Only a tracking path for this customer under `batchJobStatus` is used.
The worker observes `Retry-After` on acceptance and status reads, with a default of 30 seconds.
It makes at most 40 status reads per job, including failed reads and throttling. A finished batch
can contain failed devices. Matching requires an unambiguous serial or product key in both directions.
A missing or contradictory match, unreadable final answer, or exhausted attempts gives an unknown
result and a failed local batch. No automatic resubmission takes place. Without a worker or when
queueing fails, accepted uploads remain submitted and require a manual check in Partner Center.

For upload, group creation and removal, a failed inventory read before dispatch returns
`PARTNER_CENTER_NOT_SENT`, also when the sign-in is throttled or unreachable. A refused or
unreadable sign-in and credential failures return `PARTNER_CENTER_AUTHORIZATION_FAILED`. Both mean no device change was sent. The status
is 502, or 429 with the provider's `Retry-After` when throttled. Any batch already
created is marked failed with a plain-language reason on each row. The same applies when the
customer is suspended or loses Autopilot between these checks and the write, which returns 403.

Before sending an upload or group creation, the API saves the device rows, tracking
record and a `requested` audit event together. After dispatch, a lost connection,
timeout (including HTTP 408) or 5xx returns 502 `PARTNER_CENTER_RESULT_UNKNOWN`. Operations shows a failed batch
with `unconfirmed` rows. Check Partner Center before trying again. A 202 without a usable
status link also directs the operator to check Partner Center.
Other 4xx refusals remain failed. The API audits the outcome and never repeats the write.

### Create a Device Group with initial device(s)

`POST /api/v1/.../devices/autopilot/device-groups`

Request options:
- `multipart/form-data` with `file` plus optional `deviceGroupId` and `deviceGroupName`
- `application/json`

JSON body:

```json
{
  "deviceGroupId": "GMNEW",
  "deviceGroupName": "GMNEW",
  "devices": [
    {
      "serialNumber": "ABC123",
      "windowsProductId": null,
      "hardwareHash": null,
      "manufacturer": "Dell Inc.",
      "model": "Latitude 3540"
    }
  ]
}
```

Rules:
- Empty Device Group creation is not supported
- At least one valid device is required
- Send either `deviceGroupId`, or `deviceGroupName`, or both with the same value
- The public contract treats Device Group ID and Device Group name as the same Partner Center `batchId` value
- Current Partner Center discovery state is checked before create to detect already-present or other-group conflicts
- On Partner Center `812 ZtdDeviceNotFound`, return:
  - `Partner Center could not find this device using the provided manufacturer, model, and serial number. Check the OEM-provided values and try again.`

### Remove devices from a Device Group

`DELETE /api/v1/.../devices/autopilot/device-groups/{deviceGroupId}/devices`

Request body:

```json
{
  "deviceIds": ["device-1", "device-2"]
}
```

Rules:
- Max `100` device IDs per request
- The backend validates that requested devices belong to the specified customer and Device Group before delete
- A separate removal returns 409 `MOVE_RUNNING` while a move for this customer uses the
  group as a source or destination. Wait for the move to finish in Operations. If the
  unfinished move's groups cannot be read, the same conflict blocks all separate
  removals for that customer until the worker or recovery check closes the move, which needs background jobs.
  Check Operations before trying again.
- A device found in another Device Group returns `403`
- A missing device is returned as a per-device failed result
- HTTP 200 includes one result per distinct device in request order. `success` means removed,
  `failed` means missing or refused, `unconfirmed` means an unexpected error, lost answer,
  HTTP 408 or 5xx, and `not_attempted` means no delete was sent, including a failed sign-in
  after earlier removals.
- A `requested` audit event precedes the first delete. A later exception stops the list
  and preserves earlier results in the final audit event and HTTP 200 response.
- A provider 429 stops the list. Even on the last device, `retryAfterSeconds` gives the
  wait in seconds from `Retry-After` (default 30). Stop sending further chunks.
  This optional field is null otherwise.
- `failedCount` counts all results other than `success`. Check individual statuses before retrying.
  An uncertain answer stops further deletes. Check Partner Center before trying again.
  Once deletion begins, the API finishes recording and auditing the results even if the browser disconnects.
- Removing the last device can also remove the now-empty Device Group in Partner Center

Response shape:

```json
{
  "operationId": "guid",
  "deviceGroupId": "HLDG",
  "deviceGroupName": "HLDG",
  "requestedCount": 2,
  "succeededCount": 1,
  "failedCount": 1,
  "retryAfterSeconds": null,
  "results": [
    {
      "deviceId": "device-1",
      "status": "success",
      "message": "Device removed."
    },
    {
      "deviceId": "device-2",
      "status": "failed",
      "message": "This device was not found in Partner Center for this customer."
    }
  ],
  "notes": [
    "Removing the last device can also remove the now-empty Device Group in Partner Center."
  ]
}
```

### Move devices and read results

Both route families above use the device write roles for preflight, start, list and detail.
Customer routes require customer scope and Autopilot access. Partner routes check the partner role first.
Each operation lookup includes the local customer ID. Another customer's operation returns 404.
A disabled write switch or job server returns 403 `DEVICE_CHANGES_DISABLED` before either POST reads JSON.

Send the same shape to `POST .../moves/preflight` and `POST .../moves`.

```json
{
  "devices": [
    { "deviceId": "old-1", "sourceDeviceGroupId": "A" },
    { "deviceId": "old-2", "sourceDeviceGroupId": "C" }
  ],
  "targetDeviceGroupId": "B",
  "createTarget": false,
  "confirmNotProven": false
}
```

- Select 1–100 distinct IDs and an existing destination different from every source. Omit
  `createTarget` or send `false`. Both POSTs return 409 `MOVE_PREFLIGHT_FAILED` for `true`,
  a missing destination or a selection that would leave any source group empty. At least one
  unselected device must remain in each source group so the worker can attempt a return.
  To create a group, use the separate upload route with another device first.
- Moves read all group and device pages. They follow `continuationToken` in the body or
  `MS-ContinuationToken` in the response headers. A conflicting or repeated token, a duplicate ID,
  an unreadable or incomplete page, or more than 1,000 pages in a list stops the check.
  Moves check any collection totals and compare the members with `devicesCount` or `deviceCount`
  when supplied. Empty pages can lead to more pages. Ordinary reads tolerate duplicate IDs
  and stale totals. After removals, a source group summary can lag behind its member list.
  The excess count cannot exceed the number of devices removed by this move from that
  source whose old IDs are missing. Collection totals must still match. Only listed,
  unselected devices count toward keeping a source group available.
- Preflight returns 200 with `{"notProvenDeviceIds":["old-1"]}`. Start repeats all checks from live
  inventory, including the original deployment profile. A saved inventory copy cannot authorize a move.
  Registration uses a hardware hash first, then a Windows product ID, then the exact OEM tuple.
  Earlier uploads may supply credentials only for the same customer and a matching full identity
  on a submitted or successful row. The tuple alone requires `confirmNotProven: true` or
  start returns 409 `CONFIRM_NOT_PROVEN`. Microsoft may reject both registration and restoration.
  The assigned user and group tag configured in Intune can be lost.
- Start returns 202 with `{"operationId":"<uuid>"}`. Only one move can run per customer (409 `MOVE_RUNNING`).
  Start also checks for a separate removal already in progress in any selected group. An
  outstanding removal request blocks start for up to one hour or until its result is recorded.
  This and other preflight conflicts return 409 `MOVE_PREFLIGHT_FAILED`. Malformed selections return 400.
  A queue, audit or storage error stops publication. Check Operations before resubmitting an uncertain request.
- Before every removal, including a retry, the worker checks the destination and all remaining
  source groups again. This also applies to moves queued before the update. A device whose
  removal has already started continues through verification and recovery.
- The worker checks removal, polls registration, verifies destination membership using the new
  device ID or exact identity, then restores and verifies the original `o_o_b_e` profile.
  If the destination disappears before registration or Microsoft refuses the registration,
  the worker checks for the device again before trying to return it to its original group.
  New moves never create groups. If the original group is also gone, the result is `restore_failed`.
  An older move that already removed a device may make one recorded creation attempt. If it
  requested a new destination and both groups are gone, it can create the destination with
  the removed device. An older move returning a device can instead recreate the missing source.
  A dispatched creation is never replayed, even after a 429 or restart.
  The [device list example](https://learn.microsoft.com/en-us/partner-center/developer/get-a-list-of-devices-for-the-specified-batch-and-customer)
  shows an explicit null `o_o_b_e` value for no assigned profile. The worker can assign the
  saved profile in this case. Missing or contradictory policy values cannot verify assignment.
  Unclear writes are reconciled by reading Partner Center. No competing registration
  is sent. Only `moved` allows the next device to start. Even after a successful restoration,
  all remaining devices are skipped and unchanged. Start a new move without the refused device.
- After a 429 or a failure to obtain a token, the worker waits for `Retry-After` (default 30 seconds),
  checks inventory again and retries eligible writes. If a device awaiting removal is missing,
  including after a throttled DELETE, the row fails with recovery guidance. The worker cannot
  tell who removed it and does not register it automatically. If a DELETE retry after a
  429 returns 404, the worker checks inventory again before reporting the result. A pending
  attempt saved by an older version may also have been throttled. If the inventory cannot
  be verified, the outcome is unconfirmed.
  Partner Center can accept a registration that it answered with 429. The worker retries an
  eligible registration only after an inventory read that began at least two minutes later.
  If the device appears before that, the move ends as `unconfirmed` and nothing is sent. A device that appears even later can still be registered twice.
  The limit is 40 attempts per device for each of removal, target registration, restoration
  and profile assignment. A local credential read failure or a change of credentials during sign-in
  leaves the write attempt available for a later inventory check and retry. The counters and deadlines survive a restart. Connection failures,
  timeouts and 5xx responses after dispatch only trigger read checks.

`GET .../operations` returns `items` with the latest 20 tracked operations and any active move.
`GET .../operations/{operationId}` returns the summary and every row in request order.

```json
{
  "operation": {
    "operationId": "00000000-0000-0000-0000-000000000001",
    "kind": "move",
    "status": "completed",
    "total": 1,
    "succeeded": 1,
    "failed": 0,
    "createdAt": "2026-12-01T10:00:00Z",
    "updatedAt": "2026-12-01T10:04:00Z"
  },
  "results": [{
    "row": 1, "deviceId": "old-1", "serialNumber": "Example-1",
    "sourceDeviceGroupId": "A", "targetDeviceGroupId": "B",
    "status": "moved", "message": null, "notProven": true
  }]
}
```

Summary `kind` is `move` or `upload`. Status is `importing`, `submitted` when automatic checks
are unavailable, `completed` or `failed`. Failed counts include unknown results, restorations and skips.
Move progress includes `pending`, `removing`, `removed`, `registration_sent`, `registering`,
`checking_registration`, `profile_sent`, `assigning`, `checking_profile` and `restoring`.
Final move results are `moved`, `restored`, `failed`, `restore_failed`, `unconfirmed` or `skipped`.
Uploads use `submitted`, `success`, `failed` or `unconfirmed`, with null source and device ID.
`unconfirmed` means the full move or upload could not be verified. Follow the row message.
For a `restore_failed` or `unconfirmed` move, or a `failed` row reporting a missing device,
check all groups and pending requests in Partner Center.
Wait for pending requests to finish and check again. Register the device again only if it is still
missing, then verify its deployment profile. The row message identifies the original group
when it can be read.

If a move checkpoint cannot be read or a row is missing, details show an `unconfirmed`
result with instructions to check registration and profile in Partner Center. Unavailable
device and source IDs are null. The destination and serial are empty when unavailable.
The worker checks the whole move before contacting Microsoft. It closes a damaged move
as `failed` without a provider call, keeps finished results and marks unfinished results
`unconfirmed`. A single audit event records the closure. With jobs enabled, the recovery
check runs every ten minutes and can also close an unlocked move after at least 15 minutes
without progress. It skips a move while another worker holds its lock.
No registration credentials, tracking payloads or raw provider errors are returned by these routes.

The Operations list shows `succeeded + failed` as checked, out of `total`. Only `succeeded` counts
confirmed registrations or moves. The drawer uses individual results to distinguish `failed` and
`restore_failed` from `unconfirmed`, restored and skipped rows. Automatic refresh reads status only.
The customer-scoped device page accepts `tab=operations&operationId=<id>` to open a specific result
for a user with operations access.

### Current Partner Center write reality

- Upload to an existing Device Group is proven with the current app-only integration
- An earlier app-only upload created a group with devices. Microsoft [lists App+User for new batches](https://learn.microsoft.com/en-us/partner-center/developer/upload-a-list-of-devices-to-create-a-new-batch-for-the-specified-customer). Check support for your installation before using that upload.
- STYRIMP requires at least one valid device to create a Device Group.
- Delete is proven with the current app-only integration and returned synchronous `204 No Content` in the proven case
- Background moves require both switches. End-to-end registration, restoration and profile assignment still need a real test device.
- Rename Device Group is not enabled
- The customer-tenant Microsoft Graph import path remains paused and deferred

---

## Legacy or internal active routes

These routes currently exist, but they are not the public Wave 1 versioned contract.

| Method | Route | Status |
|--------|-------|--------|
| GET | `/api/me` | Legacy alias of `/api/v1/me` |
| GET | `/api/modules` | Legacy alias of `/api/v1/modules` |
| POST | `/api/auth/sync-login` | Finishes staff sign-in. Creates or updates the staff record and audits it. A stale customer link requires a fresh staff callback as described above. Refused accounts get 403 before provisioning. This route never creates customers or calls Partner Center |
| GET | `/api/admin/customers` | All customers, including suspended accounts. `autopilotPartnerCenterLastSyncedAt` uses the newer of the last successful sync event and stored device timestamps. Nullable `autopilotPartnerCenterLastFailedAt` records the last failed attempt |
| POST | `/api/admin/customers` | Internal admin route, not yet v1-prefixed. The tenant ID must be a GUID that Partner Center confirms as a customer: 400 when it does not, 502 when Partner Center cannot be asked. Nothing is stored in either case. Creation verifies again and uses the submitted name. Optional booleans `licenseBilling` and `azureBilling` grant `costs` and `azure-costs` independently. Both default to false. |
| GET | `/api/admin/customers/{customerId}` | Requires exact `Partner.Admin`. Customer summary with the same sync timestamps as the list, plus the customer's `tags`. A provisioned user with a different or unrecognised tenant appears as Unknown with no account details or role. A user’s `role` is the last known role or the empty string when unknown. Optional `accountSource` is `guest`, `customer` or null when unknown. Optional `approvalStatus` reports the linked customer identity state, otherwise null. Optional `guestSuspended` reports a STYRIMP suspension for an MSP guest, otherwise null. Former guests have no access |
| POST | `/api/admin/customers/{customerId}/suspend` | Exact `Partner.Admin`. Immediately block portal access, audit `customer.suspended` and return the customer summary. Unknown ID returns 404 |
| POST | `/api/admin/customers/{customerId}/users/{userId}/role` | Requires `Partner.Admin` and an exact assignable customer role. Returns 409 for a former guest record. Approve an organisation request instead |

---

## Planned, paused, or not yet implemented

These route groups are planned but do not currently exist as active public routes.
Do not create them speculatively.

- `GET /api/v1/customers/{id}/devices/autopilot/batches`
- `GET /api/v1/customers/{id}/devices/autopilot/batches/{batchId}/devices`
- `GET /api/v1/customers/{id}/devices/autopilot/batches/{batchId}/export`
- `PATCH /api/v1/customers/{id}/devices/autopilot/devices/group-tag`
- `POST /api/v1/admin/customers/{id}/devices/autopilot/devices/group-tag`
- `POST /api/v1/admin/customers/{id}/verify`
- `GET /api/v1/admin/customers`
- `GET /api/v1/admin/customers/{id}`
- `/api/v1/customers/{id}/licenses`
- `/api/v1/customers/{id}/subscriptions`
- `/api/v1/customers/{id}/costs`
- `/api/v1/customers/{id}/invoices`
- `/api/v1/admin/commerce`
- `/api/v1/admin/costs`

### License and Azure requests

STYRIMP records local requests. A partner administrator places the order or makes
the change manually in Partner Center, then marks the request completed here.
`LICENSES_PROVIDER_WRITES_ENABLED=false` and `providerWriteAttempted=false`.
No decision initiates a checkout, purchase, subscription change or Azure write.

The two route families use `{module}` equal to `licenses` or `azure`.
Customer routes require authentication, an active customer, customer scope and
the named module. Partner users can work on active customers independently of
portal module settings. Reopening or reporting an incomplete approved license request
requires the partner to allow Licenses for the customer. Orders includes Azure requests only for users who can open Azure.
Without Azure, the licenses route omits Azure requests, returns 404 for attempts to withdraw them
and refuses new Azure requests with 403. The license subscription list, billing estimate, Overview
and alerts omit Azure plans. An Azure plan also returns 404 for a seat lookup. Alert counts and
dates include only visible requests.

| Method | Route | Access and result |
|---|---|---|
| GET | `/api/v1/customers/{customerId}/{module}/actions` | Own customer, a role that opens Licenses. Array of request summaries, most recently updated first |
| GET | `/api/v1/customers/{customerId}/{module}/actions/page` | Same access and summaries as the module’s actions list. No customer export |
| POST | `/api/v1/customers/{customerId}/{module}/actions` | Customer.LicenseManager or Customer.Admin. Returns the new summary |
| POST | `/api/v1/customers/{customerId}/{module}/actions/{actionId}/cancel` | Customer.Admin, or the creator while still Customer.LicenseManager, may withdraw a waiting request. No body required |
| GET | `/api/v1/admin/requests` | Exact Partner.Admin. License and Azure requests across active customers |
| GET | `/api/v1/admin/requests/page` | Exact Partner.Admin. Filtered page across active customers |
| GET | `/api/v1/admin/requests/export` | Exact Partner.Admin. Audited CSV of all matching requests across active customers |
| GET | `/api/v1/admin/customers/{customerId}/{module}/actions` | Partner.Admin. Same list |
| GET | `/api/v1/admin/customers/{customerId}/{module}/actions/page` | Exact Partner.Admin. One active customer’s module actions |
| GET | `/api/v1/admin/customers/{customerId}/{module}/actions/export` | Exact Partner.Admin. Audited CSV of matching actions for that customer |
| POST | `/api/v1/admin/customers/{customerId}/{module}/actions` | Partner.Admin |
| POST | `/api/v1/admin/customers/{customerId}/{module}/actions/{actionId}/decision` | Exact Partner.Admin. Returns the updated summary |
| DELETE | `/api/v1/admin/customers/{customerId}/{module}/actions/{actionId}` | Exact Partner.Admin. Returns `{ id }` |
| POST | `/api/v1/admin/customers/{customerId}/licenses/actions/{actionId}/assigned-seats` | Exact Partner.Admin. Saves, corrects or removes the assigned seats of an open seat reduction. Returns the updated summary |

The read-only all-customers list returns `{ items, finishedLimit, finishedTruncated }`.
Each item is the partner request summary with an additional `customerName`.
Items sort by the most recent update first, then by ID. Every open request is
included. The list includes the latest 500 finished requests (`executed`,
`rejected`, `cancelled`, `failed`). `finishedTruncated` indicates that the number
of finished requests exceeds `finishedLimit`. An optional `requestId` (UUID)
also includes that request if older and still available for an active customer.
Select one customer to read its full history through the existing actions route.

The all-customers Orders page uses `/api/v1/admin/requests/page`. Its response is
`{ items, nextCursor, total, counts, linked, standing }`. Each page contains up to 50 partner
summaries with `customerName`. `standing` counts all `waiting` and `approved` requests, whatever the filters. The following optional parameters also apply to export.

- `status` selects `open` (default, waiting or approved), `pending_approval` (including
  legacy waiting states), `approved`, `executed`, `rejected`, `cancelled`, `failed` or `all`.
  `counts` includes each category after applying type and search. `total` is the selected category count.
- `type` selects one action type listed below. An empty value includes every type.
- `search` takes up to 256 characters without control characters and matches a literal substring
  ignoring case in the customer, request title, action label, requester, subscription, offer or SKU ID,
  request note or most recent decision note. Staff can also search by request ID.
- `sort` accepts `updated` (default), `created`, `request`, `customer`, `status`, `quantity` or
  `creator`. `direction` accepts `desc` (default) or `asc`. Ties always use ascending request ID.

For one customer, `actions/page` also returns `standing` and adds `types` (distinct visible action types before
filters) and `hasActions` (whether any matching row offers a decision, completion
or withdrawal) to the same envelope. The filter parameters are the same. Each item and
the linked request have exactly the fields and permissions of the corresponding `actions`
response. The `customer` column is unavailable for search, sort and export. Search and
sort use the visible requester label, including “Your partner”. The Azure route includes
only Azure actions. The licenses route includes Azure actions only with Azure access.
The same limits apply to counts, links and exports. Cursors also bind the customer,
audience, route and current access to both modules. These responses use `Cache-Control: no-store`.

Only the page endpoint accepts `requestId` and `cursor`. `requestId`, a UUID,
looks up a separate `linked` summary for an active customer, even outside the filter.
Otherwise `linked` is null. Pass the opaque `nextCursor` unchanged (up to 4,096 characters)
with the same filters and order. Null ends the list. Each page uses a consistent database
snapshot. Later pages reflect later changes. A server restart expires cursors. Then start again without one.
Invalid, duplicate or unknown parameters and mismatched cursors return 400.

Export requires `columns`, a comma-separated list of distinct sort keys or `actions` in the
desired order. The CSV uses those keys as headers, UTC timestamps, normalized status codes
and spreadsheet formula protection. It includes all matches in sort order up to 10,000 rows.
Above that limit it returns 400 and asks for narrower filters. A successful export records
`licenses.requests.exported` with the columns, row count, type, status and whether search was used.

Creation accepts `actionType` and optional `confirmationNote` (up to 2,000 characters).
A license `buy` needs `targetOfferId` or `targetSkuId` and positive `requestedQuantity`.
For changes to existing license subscriptions, STYRIMP saves the synchronised subscription name
as `productTitle`. Lists use the same customer's current subscription name for older requests
without a title. Orders uses that name for display, search, sorting and CSV export.

The optional `productTitle` (up to 200 characters) cannot identify an offer.
For both customer and partner submissions, the server uses the license shop's
active list for the customer's market and checks today's effective commercial
offers, including trials. The product and SKU must agree across the supplied
IDs. The server checks any supplied term and billing plan together and saves
the catalogue SKU title in place of the submitted label. An unavailable offer
or choice returns 400 without saving a request. With no active list or an
unreadable catalogue, the server keeps the submitted label for manual review.
Requests do not store prices.

Optional `termDuration` accepts
`P1M`, `P1Y` or `P3Y` and `billingPlan` accepts `Monthly`, `Annual`, `Triennial` or
`None`. License changes (`change_quantity`, `cancel`, `suspend`, `reactivate`) require
a stored subscription of this customer identified by `partnerCenterSubscriptionId`.
Only active subscriptions allow seat changes, cancellation or suspension.
Only suspended subscriptions allow reactivation. Other states and Azure plans
are refused with 400. Use the Azure page for subscriptions under a plan.
A quantity change needs a different positive total or a nonzero `requestedSeatDelta`
that leaves at least one seat. Existing license clients with Azure access may still submit
`azure_plan_create` or `azure_subscription_create` with the latter requiring
`targetAzureSubscriptionName`.

For immediate requests in both modules, `approval_required` creates a `pending_approval` request.
`self_service` creates an `approved` request and identifies the customer setting
as the approver. `view_only` blocks creation for everyone (403) and leaves existing
requests open to decisions and withdrawal. Waiting includes `pending_approval`,
`draft`, `pending_confirmation` and `blocked_provider_writes_disabled`.

**License changes at renewal**

Subscription summaries include `renewalRequest` with `possible`, nullable `date` (YYYY-MM-DD)
and nullable `reason` explaining an unavailable choice. The renewal date is the day after the
inclusive UTC term end. Deadlines use Europe/Vienna calendar days. STYRIMP requires an active
seat subscription with a known auto-renew setting, a product, SKU and availability in
the offer ID, license billing, a known commitment start and end, a future renewal date
and a successful license sync within 48 hours that included the subscription. The row's
`lastSeenAt` must match that sync. The last stored end alone cannot confirm a term.
With auto-renew off, only cancellation is available. In that case
`renewalRequest` has `possible: false`, the date and optional `cancellationPossible: true`.
Seat reductions require `possible: true`.

For license `change_quantity` (reduce the total to at least one) or `cancel`, submit
`atRenewal: true` and the displayed `renewalDate` (YYYY-MM-DD) together. Omit both for
an immediate request. Only one license request may be open for a subscription, including
immediate changes and changes at renewal. Creation and reopening lock the same
subscription, including older spellings of its ID, before checking for open requests.
A creation conflict identifies the blocking request to staff. Customers can withdraw
a waiting request they control or ask their partner to close an approved one.
Conflicts, mismatched dates, increases at renewal and unsupported actions return 400. Under the subscription lock the
server rechecks freshness and consistency of the subscription, customer, offer, product
and SKU identifiers. Supplied target offer, SKU, term and billing cycle must match the
current subscription. A mismatch returns 400.

The stored statuses `renewal_pending` and `renewal_approved` count under waiting and approved
in Orders. Approval moves the former to the latter. Self-service starts approved.
Request summaries add nullable `renewal` with `date`, original `seats`, `state` and nullable
plain-language `reviewReason`. Open states are `waiting`, `approved`, `due_soon` (one to
seven days), `due`, `unconfirmed` and `needs_review`. A stale sync alone cannot trigger
review. Refresh before approving or completing an unconfirmed request. A changed term,
seat count, inactive or missing subscription or passed date requires review even if
inventory later matches. Auto-renew off requires review for a seat reduction. For an
approved cancellation it is expected and sends no review reminder. Staff then receive
`renewal.confirmCancellation: true` and must include a note confirming the end of term
is set to Cancel. Completed requests have no review reason. A partner administrator can reject
or withdraw a request in review, or complete it with a note. Approval is unavailable.
Completion records manual scheduling in Partner Center and returns `executed` with state
`completed`. Rejection and withdrawal use the ordinary statuses with state `closed`.
No request changes Microsoft inventory. The CSV supports `renewalDate` as a column and sort
key, includes it automatically when exporting renewals and preserves their stored statuses.

**Approved license changes**

Partner administrators may receive `alreadyVisible` with `observed` (seat count or status)
and `readAt` (UTC) on an approved request to change seats, cancel, suspend or reactivate.
The request must record the starting and expected values.
The last license sync before approval must still show the starting value.
A complete license sync after approval must show
the change on that subscription within the same commitment. At renewal, only the outcome
described below counts. A scheduled action is insufficient.

The server checks the latest inventory on each read. It omits the field after a failed
sync, after 48 hours, or while the customer, licenses or sync is off. Ambiguous matches,
competing requests and a value that was reached and lost also rule out a hint.
There is no hint for purchases, Azure or older requests without a starting value.
Every successful sync since creation must have checked the request. An earlier completion
on the subscription must have been confirmed no later than the starting sync. An
immediate change that could not be checked no longer counts when it was completed more
than seven days before that sync. Two requests
for the same renewal cannot both claim its outcome.

The `complete` decision still requires `Partner.Admin`. Orders sends the optional
`hintReadAt` (UTC) from `alreadyVisible.readAt` when completing from a hint. The server
checks again under lock. A newer read showing the same change is accepted. Missing or
changed evidence and a second completion return 409. Omit `hintReadAt` for ordinary
manual completion. The hint never completes a request or sends mail.

**Checking completed license changes**

Completion stays manual. On completed seat, cancellation, suspension and reactivation
requests for an existing license subscription, partner administrators receive optional
`verification` with `state` (`pending`, `confirmed`, `differs` or `uncheckable`),
nullable `readAt` (UTC), `observed`, `reason`, `expectedTotal` and boolean
`waitingForSync`. Customer users receive only `confirmedByMicrosoft: true` for a
confirmed result. A seat request records its expected total at creation. A delta
without a known original total cannot be checked.

At minute 45 each hour, the job checks for a successful license sync after completion
and within the last 48 hours. A stale sync leaves the stored result unchanged. Inactive
customers and those with licenses or license sync off are skipped, including for renewal
reminders. Immediate changes use the synced seat count or status. Immediate cancellation
requires `deleted` in the current sync. A missing subscription, including a deletion
retained from an older sync, stays pending until a sync at least 26 hours after
completion, then gives `uncheckable` with `checksAgain: true`.

Before renewal, the job reads the subscription by ID. A match stays `pending` with
optional `matchesAtLastCheck: true` and `readAt`. Staff see the observation. The job
keeps checking. An effective date may fall on the last UTC day of the term or the
renewal day. An undated instruction needs the same commitment end in the detail.
A conflicting schedule gives `differs`. With auto-renew on and no instruction, the
job waits 26 hours after completion before reporting a difference.

From midnight UTC on the renewal date, the job waits for the next license sync.
It stops reading the schedule. Paired commitment dates must be valid and agree on
the UTC day. Midnight and the last second of that day count as the same date.

- For cancellation, the current sync must report `deleted` with the requested last
  UTC day as the commitment end. With that end date, `disabled` and `expired` stay
  `pending` until a later sync shows the outcome. An active subscription from the
  day after renewal gives `differs` even if commitment dates are missing or unclear.
  A deletion after the subscription was still active more than two days after renewal
  gives `uncheckable`.
- For fewer seats, the new active commitment must start on the renewal date with
  the requested seats and the original product, SKU, term and billing cycle.
  Conflicting or unreadable product and SKU IDs cannot establish a match. From the
  day after renewal, an active subscription with another seat count gives `differs`.

A later term cannot confirm either request. Missing evidence stays pending on
renewal day, then gives `uncheckable` with optional `checksAgain: true`, and newer
license syncs can still settle it. A difference stays in Overview until a matching
read, or until a cancelled subscription has ended and only waits for deletion. The
job keeps checking differences even after a later request is completed. That
completion makes other unresolved checks `uncheckable`. A change made now does not
replace an earlier request for the renewal. When a later request changed the seats
after the renewal, the earlier one is never confirmed. A difference then ends as
`uncheckable` once a newer sync shows the requested total with the original offer. From the eighth day after renewal,
another seat count is no longer reported as a difference. A change made now that was
completed more than seven days before its first check gives `uncheckable`.
Conflicting totals, invalid confirmation dates and stored confirmations without
a matching outcome also give `uncheckable`. Duplicate subscription IDs across
any pages fail the sync and leave the last inventory in place.

The job validates requests before queuing reads and again under lock. It checks
the oldest outstanding reads first, makes at most 50 detail reads per run
and stops on 429, respecting `Retry-After`. It records state transitions in
`licenses.commerce_action.verified` without changing the decision or sending mail.
Refreshing the read time alone creates no audit event.

**Assigned seats entered by staff**

For a seat reduction, staff can record how many seats are assigned, as they read it in the
Microsoft 365 admin center. STYRIMP does not read this number. It only warns, and no
decision depends on it.

Summaries from the `/api/v1/admin/` routes carry optional `seatEvidence` for seat
reductions, for exact `Partner.Admin` only:

```json
{
  "purchasedSeats": 10, "requestedTotal": 6, "belowAssigned": true, "canEdit": true,
  "assigned": {
    "seats": 8, "readAt": "2027-01-15T09:00:00+00:00", "enteredAt": "2027-01-15T09:02:11.1234567+00:00",
    "enteredBy": "Robin Admin", "olderThanSevenDays": false
  }
}
```

A request is a seat reduction when that was recorded with it: a lower total than the
subscription had then, a negative change or a change at renewal. A later seat count never
turns another request into a reduction. An older request with a new total and no recorded
starting count has an unknown direction and carries no `seatEvidence`.

`purchasedSeats` is from the last license sync. It is null for a subscription that is no
longer listed. It and `requestedTotal` are null when unknown. `assigned` is null without an entry, which means unknown, not zero.
`belowAssigned` is true only when the requested total is lower than an entry. Customer
routes never return `seatEvidence` and have no route that writes it. Exports, webhooks
and the integration API leave it out.

The write body is `{ "assignedSeats": 8, "readAt": "2027-01-15T09:00:00Z",
"expectedEnteredAt": null }`. `assignedSeats` is a whole number from 0 to 1,000,000 and
`readAt` may be at most five minutes ahead of the server. Send `assignedSeats` and
`readAt` as null to remove the entry. `expectedEnteredAt` is `assigned.enteredAt` as you
last read it, or null when there was none. A different entry, a closed request or
unreadable history gives 409. Anything that is not a seat reduction, or an invalid
value, gives 400. The request's `updatedAt` does not change.

The admin `POST …/licenses/actions` also accepts optional `assignedSeats` and
`assignedSeatsReadAt` for a new seat reduction, with the same limits. A refused value
records no request. Customer routes answer 403 when either field is sent. Each save and
removal is audited as `licenses.commerce_action.seats_recorded` or `seats_removed` and is
visible to partner administrators only.

The decision body is `{ "decision": "reject", "note": "Duplicate request" }`.
Notes are customer-visible and limited to 500 characters. Orders also sends
optional `expectedUpdatedAt` from the summary. A different UTC timestamp under
lock gives 409, including after a reopen and a second completion.

| Decision | From | Result |
|---|---|---|
| `approve` | Waiting | `approved` (to order) |
| `reject` | Waiting | `rejected`, requires a nonblank reason |
| `reject` | Approved license request | `rejected`, requires a nonblank reason. Staff see **Could not complete** and the customer sees the reason |
| `reopen` | Completed license request | `approved`, or `renewal_approved` for a renewal. Requires a nonblank note |
| `complete` | Approved | `executed` (completed), sets `executedAt`. Order reference or note is optional |
| `cancel` | Waiting or approved, or a legacy license request in `executing` | `cancelled` (withdrawn) |

Only exact `Partner.Admin` can reopen or report an incomplete approved request.
Use the licenses decision route. Neither action applies to Azure, including in
the combined inbox. Rejection uses the usual decision email settings. For an
approved request the customer portal and decision email explain that the partner
could not complete the request and give the reason.

Only an exact `Partner.Admin` can withdraw an approved request, a legacy license
request in `executing` or an open request with unreadable history. Recovery checks
the module of the request. An Azure request with unreadable history can be
withdrawn with Azure enabled even when Licenses is off. Legacy requests remain
in Open until withdrawn. Check Partner Center first. Withdrawal leaves
any actual order untouched and preserves unreadable metadata verbatim in the
record and the withdrawal audit event.

Reopening is available through 30 elapsed days after `executedAt`. It clears
`executedAt`, verification and the previous approval hint. The history retains
the original completion and check, who reopened it, when and why. The event is
`licenses.commerce_action.reopened`. Its audit details include `previousExecutedAt`,
`previousCompletedByUserId`, `previousVerificationState` and `previousVerificationReadAt` when available.
No email is queued. A waiting email for the old completion stops before delivery. Mail already in transit may arrive.
Verification waits for another manual completion and a subsequent sync.

Reopening returns 409 and leaves the completion intact in these cases.

- A different open request or a completion at the same time or later on this
  customer's subscription blocks reopening. The message identifies that request.
- Partner Center already confirmed the result, or the last complete sync shows
  the requested immediate change. This prevents a repeat when a recent sync
  already showed the change before staff marked it completed and the follow-up
  read was skipped. The locked check uses the same outcome rules as the hourly job.
- A seat change by a delta has no recorded target total. Orders omits Reopen
  for these requests. Check the seat count in Partner Center.
- The renewal day has arrived in Europe/Vienna, or the current subscription can
  no longer confirm the original term and seats. A previous term cannot be scheduled again.
- The subscription is missing from the last successful sync, deleted, or its
  recorded offer or term no longer matches. Sync licenses and check the current subscription.
- A readable active price list no longer offers the requested purchase and terms.
  Reopening preserves the original product and never fixes a price. As at creation,
  with no readable list staff check the offer and price manually. Changing the
  active list, market or effective day while reopening requires a retry. Purchases
  are never verified automatically. First check for an existing order in Partner Center.

DELETE permanently removes only waiting, rejected or withdrawn requests.
Withdraw an approved request first. The audit event keeps the local request
fields. Outbox rows cascade, though a message already in transit may still arrive.
Creation and changes are atomic with their audit events. Each mutation, including deletion,
rechecks active status inside the transaction. If suspension wins the customer lock, the
request returns 403. If the request wins, suspension waits for it to finish. Validation and access
refusals leave the request untouched. A competing or invalid transition returns
409 with `{ message, status }` describing the current state. Reload the list.
Invalid values return 400, insufficient rights 403 and a missing request or
mismatched request/customer pair 404.

Summaries add `decidedAt`, `decidedByDisplayName`, `decisionNote` for the latest
decision, `productTitle`, `termDuration`, `billingPlan`, `azureSubscription` and
the per-user flags `canCancel`, `canDecide`, `canComplete`, `canDelete`.
`canDecide` means that rejecting is possible. A renewal in state `needs_review` or `unconfirmed` cannot be approved.
Optional staff flags `canReopen` and `canReportIncomplete` offer the corresponding
actions. Reopening rechecks inventory and conflicts on submission. A rejection
after approval adds `couldNotComplete: true` for both audiences. Both see
`reopened: true` when reopening is the latest decision. Staff also receive
`expectedTotal` on approved seat changes requested as a delta when the recorded
target is available. The target stays the same after reopening.
Customer users see partner staff as “Your partner” with no employee email.
Rejection reasons are separate from `failureReason`.

The nullable `offerChecked` field on partner summaries is true for verified
license purchases and false when the catalogue was unavailable at submission.
Later decisions preserve the value. Customer users, older requests and other
action types always get null. The integration API omits this field.

### License shop

- `GET /api/v1/admin/customers/{customerId}/licenses/catalog` requires a partner role.
- `GET /api/v1/customers/{customerId}/licenses/catalog` requires customer scope and the `licenses` module.

Both return `{ market, listMonth, items }` in one local read. The customer's billing
market overrides the default billing market. The active current UTC month wins,
followed by the newest earlier active month. With no matching list the response
is HTTP 200 with a null `listMonth` and an empty array. An unreadable list returns
503. The shop makes no Partner Center requests.

Each item represents one effective commercial product and SKU and has
`productId`, `skuId`, `productTitle`, `title`, `description`, `category`, `trial` and
`terms`. Each distinct term has `termDuration` and `billingPlan`. Numeric SKU IDs
omit leading zeroes. The shop hides trials by default and labels them from
`trial`. The catalogue contains no financial fields. Separate `billing/prices`
requests cover the selected terms on the visible page when prices are enabled.

For a new license request the shop sends `targetOfferId` as `productId` and
`targetSkuId` as `productId:skuId`, with optional `productTitle`, `termDuration`
and `billingPlan` strings. Older drafts can omit those three fields.
The server also accepts separate product and SKU IDs, a combined
`productId:skuId` in either ID field, or `productId:skuId:availability` in
`targetOfferId`. Numeric SKU padding is ignored. A lone ID that cannot
identify both product and SKU is insufficient when the list is readable.

**License favourites**

- `GET|PUT|DELETE /api/v1/admin/customers/{customerId}/licenses/favourites` requires `Partner.Admin`. `Partner.DeviceOperator` alone is refused.
- `GET|PUT|DELETE /api/v1/customers/{customerId}/licenses/favourites` requires customer scope and the `licenses` module. Every customer role that can read the catalogue can keep favourites.

Both are exactly as open as the catalogue route beside them. They belong to the signed-in user and
the customer in the path. The user is never part of a request, so nobody can read or change the favourites
of another person, partner staff included. A body with any other field is refused with 400.
Responses are `Cache-Control: no-store`.

`GET` returns `{ items: [{ productId, skuId }] }` in the order they were added, limited to offers in the
customer's current catalogue (the same read as `licenses/catalog`). An unreadable list returns the same 503.
`GET …/favourites?view=unavailable` returns the same shape for the saved offers that are not in the current catalogue,
so the person can see what still counts toward the limit and remove it. Any other `view` value returns 400.

`PUT` adds one offer and `DELETE` removes one. Both take `{ "productId": "…", "skuId": "…" }` (JSON, 4 KB at most)
in the catalogue's normalized form: the product ID in upper case, a numeric SKU ID without leading zeroes. Equivalent
spellings are normalized and each ID has at most 64 characters. Both answer
`{ productId, skuId, favourite }` with 200 and are idempotent, also for requests that arrive at the same time. An
audit event is written only when a row really changed.

- `PUT` returns 400 when the offer is not in the current catalogue, 503 when the catalogue cannot be read and 409
  when the user already keeps 200 favourites for this customer. An offer that is already saved stays a success at the limit.
- `DELETE` needs no catalogue. It also removes an offer that has left it, but an unknown customer still returns 404 and a suspended one 403.
- All three return 403 without the right role, customer scope or module.

A favourite whose offer leaves the catalogue stays stored, is not listed in the default view and counts toward the limit. It
is listed in the `unavailable` view, and again in the default view when the offer returns. Favourites are deleted with their user or customer.

### Read-only Partner Center discovery

Read-only Partner Center catalog discovery is supported by the API and was live-proven with GET-only calls on 2026-04-24:

- `GET /v1/offers?country=AT` returned legacy offer items.
- `GET /v1/products?country=AT&targetView=OnlineServices&targetSegment=commercial` returned OnlineServicesNCE products, including Microsoft 365 Business Premium.
- `GET /v1/products/{productId}/skus?country=AT` returned SKUs for a selected product.
- `GET /v1/products/{productId}/skus/{skuId}/availabilities?country=AT` returned availability records.

Rules:
- These calls are read-only catalog discovery only.
- They must go through `IPartnerCenterAdapter`; no controller or service may call Partner Center directly.
- Catalog discovery must not create orders, carts, checkouts, subscriptions, Azure Plans, or provider-side license changes.
- The shop uses the local catalogue above. These discovery routes are separate.

API endpoints added for read-only catalog discovery:

- `GET /api/v1/admin/licenses/catalog/products?country=AT&targetView=OnlineServices&targetSegment=commercial&search=business&take=50`
- `GET /api/v1/admin/licenses/catalog/products/{productId}/skus?country=AT`
- `GET /api/v1/admin/licenses/catalog/products/{productId}/skus/{skuId}/availabilities?country=AT`

The customer routes `GET /api/v1/customers/{customerId}/licenses/catalog/products/{productId}/skus`
and `.../skus/{skuId}/availabilities` answer only for the customer's own market.
Another `country` returns 400 without a Partner Center call.

Responses include `providerWriteAttempted=false` and a plain-language message confirming no Microsoft purchase, order, or change was made.

## License frontend routes

- Partner console pages live under `/msp/…`. Old `/admin/…` page addresses answer GET and HEAD with a temporary redirect (307) to the same path under `/msp`, query kept; other methods are not forwarded. `/api/v1/admin/…` is unchanged.
- Admin license console page: `/msp/licenses`
- Customer license page: `/licenses`
- Partner administrators can open `/msp/orders?customerId=all` or `/msp/orders?customerId={id}&requestId={actionId}`. Customer users open `/orders?requestId={actionId}` in their own organisation. Only a request in the current scope can open. Orders appears with either Licenses or Azure enabled. With only Azure enabled, Orders reads the Azure actions list alone. Existing `/azure#requests` links still open the Azure request list. The old Licenses links with `tab=requests` or `tab=history` redirect to Orders.
- `GET /api/v1/admin/licenses/export` requires `Partner.Admin`. Optional `customerId` limits the CSV to that customer (404 if unknown). Omitting it exports all customers. Optional `status` accepts `active`, `suspended`, `deleted` (includes `not_returned`) or `all` (default). Optional `search` matches name, SKU part number or offer ID, ignoring case. The download name identifies its scope. Text cells guard against spreadsheet formulas. `commitment_end_date` is the UTC date or blank for unknown or unlimited terms. The final column `cancellation_allowed_until_date` contains the UTC timestamp or is blank when unknown. Optional `renewal` accepts `30`, `60` or `90` for active non-Azure-plan terms due from today through that many Vienna calendar days inclusive. Values `ending` and `renewing` select the respective 30-day Attention groups below. The value `window` selects active subscriptions from the last complete sync of customers whose sync is at most 48 hours old and whose stored `cancellation_allowed_until_date` is still ahead (see the return window filter under Subscription pages). The same rule applies to the export: only rows that the customer's last complete sync saw, and no date is read for a stale customer. It also requires the exact role `Partner.Admin` and answers 403 otherwise.
- `GET /api/v1/admin/licenses/sync/schedule` requires `Partner.Admin` and returns `{ jobsEnabled, nextRunAt }`. The next scheduled start is a UTC timestamp, or null when background jobs are off. The hourly read starts at minute 30 UTC and skips suspended customers, disabled modules and customers with automatic sync off. One failed read does not stop the remaining customers.
- Admin customer proxies:
  - `/api/v1/admin/customers/{id}/licenses/catalog`
  - `/api/v1/admin/customers/{id}/licenses/subscriptions`
  - `/api/v1/admin/customers/{id}/licenses/actions`
  - `/api/v1/admin/customers/{id}/licenses/sync/run`
- A partner can run a manual read with `POST /api/v1/admin/customers/{id}/licenses/sync/run` even with Auto-sync off. It returns `outcome` of `synced` or `superseded` (a newer sync finished first). An unknown customer returns 404, a suspended one 403. Throttling returns 429 with the provider's `Retry-After` when available.
- A license sync that cannot read Partner Center, or gets an answer it cannot read completely, returns 502, keeps the stored subscriptions and stores `licensesLastSyncStatus=failed`. After a successful sync, a stored subscription that Partner Center did not return gets the status `not_returned`: what happened to it is unknown, it is not counted, and it cannot be changed.
- Customer proxies:
  - `/api/v1/customers/{id}/licenses/catalog`
  - `/api/v1/customers/{id}/licenses/capabilities`
  - `/api/v1/customers/{id}/licenses/subscriptions`
  - `/api/v1/customers/{id}/licenses/actions`

Notes:
- Both license subscription lists include nullable UTC ISO 8601 `termEnd` and `cancellationAllowedUntilDate`, plus `noEndDate`. The latter is true for a year-9999 term end, returned as null. Otherwise a null date means unknown. Year 1 also means unknown. STYRIMP uses the UTC day of `commitmentEndDate`, then of `commitmentEndDateTime`, then of the previously stored term end, and returns it as UTC midnight. The cancellation deadline comes only from the latest stored subscription payload. It is never inferred from a purchase or a term end. It does not determine eligibility for mid-term seat reductions or block local requests.
- Both license subscription lists carry the optional boolean `isUsageBased`. It is true for items billed by use (Azure plans, the legacy Azure offer, usage billing in the stored Microsoft record). Such an item has no seats, so a `change_quantity` request for it is refused with 400 and a message that points to suspension or cancellation. The consoles then leave the seat change out.
- Both UI pages are auth-protected and currently proven to redirect unauthenticated requests to `/login`.
- Commerce action forms are safe-mode only. They save local records and explicitly warn that no Microsoft purchase or subscription change is made.
- Action tables now include the human-readable `requested by` fields from the backend summary.

### Subscription pages and saved requests

These GET routes read the local inventory only. Append each suffix to
`/api/v1/admin/customers/{customerId}/licenses/subscriptions` (Partner.Admin, also for a suspended customer)
or `/api/v1/customers/{customerId}/licenses/subscriptions` (customer scope and Licenses access).
All three apply the same Azure visibility as the full subscription list.

- `/page` returns `{ items, total, counts, current, syncedAt, nextCursor }` with up to 50 ordinary subscription
  summaries. `syncedAt` is the last successful license sync (UTC) or null, also when no row matches. `current` counts all subscriptions except deleted and unlisted ones before filtering.
  `counts` gives `all`, `active`, `suspended` and `deleted` after search and renewal filtering.
  `total` is the count for the selected status. The filters match the partner CSV above, with
  `status=active` by default. Search takes at most 256 characters without control characters.
  `sort` accepts `default` (current, suspended, historical, then largest quantity and name),
  `name`, `status`, `quantity`, `renewal`, `request` (available action), `billing`, `term`, `sku`,
  `offer`, `id` or `seen`. `direction` accepts `asc` (default) or `desc`. Missing values come
  last and ties use ascending local subscription ID. Text follows the database order, so "Plan 10"
  comes before "Plan 9". Pass the opaque `nextCursor` as `cursor`
  with the same customer, audience, access, filters and order. A null cursor ends the list.
  Restart from the first page after a 400 for an expired or mismatched cursor.
  Only the admin page with `renewal=30`, `60` or `90` adds optional `renewalPlan` to each item.
  Partner administrators keep the planner when the customer's Licenses module is off.
  `seatsLastMonth` counts active seats including trials in the previous Vienna calendar month's
  last complete inventory observation. It does not measure usage. Missing, unreadable or
  departed rows give null. `openRequestId` is the newest open license request for that
  customer and subscription, or null. Suspended customers have no link and show the open
  request status in `unavailableReason`. Optional `syncedAt` is the latest successful sync
  (UTC). `stale` flags a missing sync, one over 48 hours old or a row with a different
  `lastSeenAt`. Check `unavailableReason` for customer, date or identifier problems alongside
  `renewalRequest`.

  **Stored end of term.** On the partner routes (`/page`, `/lookup` and the full admin list), an active license
  subscription with a term adds optional `endOfTerm` `{ state, quantity, readAt, failedAt, attemptedAt, expiresAt, termDay }`
  once a read was stored or tried. `state` is `renew`, `change` (with `quantity`), `extended`, `cancel` or `unknown`.
  It is `unknown` when the value has expired, belongs to another term or a later read failed or could not be stored.
  `readAt` (UTC) is the last read that gave a value and `failedAt` is present only when the last attempt failed.
  Customer routes never contain it.

  **One rule for every end-of-term answer**, in this list, in `reducible-seats` and in `termEnds` of the Attention
  route. The server computes the term day and two instants (UTC), and clients only compare and expire:
  - `termDay` (`yyyy-MM-dd`) is the last day of the term the answer belongs to. An instruction is shown only beside a
    term that ends on that day in Europe/Vienna. A newer answer for another day means the term was replaced, so the row
    is `unknown` until its inventory is read again. An answer without `termDay` never replaces what a row with a term
    end shows. An `unknown` answer always counts.
  - `attemptedAt` is the read that decided the answer, successful or failed. Between two answers for one
    subscription the newer one counts, and `unknown` on a tie, on the server too: a value and a failure stored for the
    same microsecond are a failure. It says nothing about seat figures.
  - `expiresAt` comes with a value. It is `attemptedAt` plus 48 hours or the end of the term's last day in
    Europe/Vienna, whichever is earlier. From that instant on the value is `unknown`, also on an open page.
  The value comes from the same subscription read as `reducible-seats`, which also stores it, as does the check of
  completed requests. An hourly job (minute 15 UTC) reads it for active license subscriptions that end within 60 days
  (Europe/Vienna) of active customers with Licenses allowed and automatic license sync on: at most 50 a run and 10 per
  customer while others wait, each at most once per Vienna day and not within two hours of the last attempt, also when
  the term changed since. Each one is checked again directly before its read. A result that could not be saved counts as
  that day's attempt and hides the older value as `unknown`. The API keeps this in memory only, per customer, so after a restart the
  older value shows again until it expires and the subscription may be asked again. A 429 ends the run. Every reader dates its result by the time it asked, so
  a slow answer does not replace a later one. A stored change of the action, date or seats, and a first failure after a good read, is audited as
  `licenses.end_of_term.checked` for partner administrators.

  The list makes no provider calls. Visible planner rows use the cached
  admin `reducible-seats` read below, up to 50 attempts per run, two at a time. Readings
  expire two minutes after `readAt`. A new sync or **Check again** starts a fresh run.
  A 429 stops the run. Its `Retry-After` applies across planner views, the drawer and the
  cart. While a row is being read, or its reading was skipped or expired, the console shows the newest value
  it has with its read time, and **Not checked** when there is none. A failed check shows **Unknown** in the planner, the
  drawer, the list and the alerts on that page until a newer read succeeds.
  `renewal=window` is the return window filter for the partner route only; the customer route answers 400.
  It requires the exact role `Partner.Admin` (spelled exactly, casing included); any other role answers 403.
  It lists every active subscription, Azure plans and legacy subscriptions included, whose stored
  `cancellationAllowedUntilDate` is later than now, nearest deadline first. A missing, malformed or past
  date, a status other than active and a subscription without a stored date are left out. The date is
  never derived. Only the rows of the customer's last complete successful sync count, and only if that
  sync is at most 48 hours old (a sync in the future does not count), otherwise the list is empty and
  no date is read. The filter looks at freshness only: a suspended customer or one with automatic sync
  off still lists its windows when its last sync is fresh, unlike the Attention summary. Only this
  filter adds the optional `returnWindow` `{ syncNeeded, syncedAt, readAt }`, where `syncNeeded` is true
  for old data and `readAt` is the server time of the answer. Clients count time from `readAt`, not from their own clock. They stop showing a window at its
  deadline and after `syncedAt` plus 48 hours, and a read that meets pages of two different `syncedAt` starts again from the first page.
  The deadline says until when Microsoft allows a cancellation or seat reduction. It does not say how
  many seats can be returned. Read that with `/reducible-seats`. Deadlines are ordered with their
  fractional seconds, so a cursor never skips or repeats rows that differ by less than a second.
- `/lookup?id=…&id=…` accepts 1–50 Partner Center subscription IDs and returns an array of
  visible matching summaries, independent of the current list filters. A failed read leaves
  the saved requests unchecked.
- `/ownership` returns `{ items, total, hasAzurePlan }` for the catalogue, excluding deleted and
  unlisted subscriptions. Items group by `offerId`, `skuPartNumber`, `friendlyName` and
  `isAzurePlan` and include the summed `quantity` and subscription `count`. The name supports
  legacy offers without a SKU variant.

### Compare monthly subscription seats

- `GET /api/v1/admin/customers/{customerId}/licenses/subscriptions/seat-comparison` requires Partner.Admin.
- `GET /api/v1/customers/{customerId}/licenses/subscriptions/seat-comparison` requires customer scope and Licenses access (Customer.Viewer, Customer.LicenseManager or Customer.Admin).

Both read local history with `Cache-Control: no-store`. Omit the query to select the two
latest available months. Supply both `?from=2026-03&to=2026-04` to select a different pair.
Invalid, unavailable or unordered months and extra parameters return 400.

The response contains `months` (ascending YYYY-MM), `before` and `after` readings, `rows`
and a nullable `note` when the last successful sync could not save history. With one month
only `after` is set. Without history both readings are null and the rows are empty.
A reading contains `month`, `readAt` (UTC), `soFar` for the current Vienna month and
`early` for a past reading more than three calendar days before month end.

Each row contains `skuKey` (product and original SKU separated by a colon for partners, null for customers), `name`, `before`,
`after` and `delta` (after minus before). Each side has `state` and `quantity`.
Active subscriptions of one SKU are summed across terms. Azure plans and usage-based
offers are excluded. A measured count is `present`, including zero. A missing active SKU
in a complete read is `absent` with zero seats only if every active seat product was identified.
Otherwise the missing SKU is unknown. Missing readings or quantities give
`unknown` with null quantity and delta. Each unidentified active product gets its own
row with a null key and both sides unknown.

The latest complete eligible subscription sync in each Vienna month replaces that
month's reading. Failed, superseded or duplicate-ID reads preserve previous history.
The comparison covers 24 months, from the current Vienna month back through the preceding
23 months. Future and unreadable months are omitted. On insertion, the previous reading
within that window sets the retention cutoff 22 months before its month. Without such a
reading, pruning waits. Later months are never deleted by an earlier sync.
A stored timestamp more than an hour ahead of database time can be corrected by a new sync.
A difference of more than an hour between the application and database clocks prevents
a history write and leaves the existing readings intact. History starts with the first
successful reading after installation or upgrade. These figures describe active seats
at the displayed times and cannot establish billed charges.

### Seats available for reduction

- `GET /api/v1/customers/{customerId}/licenses/subscriptions/{subscriptionId}/reducible-seats` requires customer scope and the licenses module.
- `GET /api/v1/admin/customers/{customerId}/licenses/subscriptions/{subscriptionId}/reducible-seats` requires Partner.Admin.

Use the local subscription row `id` from the list. Both routes return `{ subscriptionId, readAt, reported, total, windows: [{ quantity, until }] }` with UTC timestamps and `Cache-Control: no-store`. The cart reads this only for reductions. `readAt` is the time Partner Center was asked. The server caches a successful subscription read for two minutes from then, per customer, subscription and inventory snapshot. The sync job never makes this call. A new read, also a failed one other than a throttle, updates the stored end of term (see Subscription pages).

The cart and ordinary subscription drawer refresh once at expiry while the tab is visible.
After that, an expired reading shows **Not checked** until the tab regains focus, becomes
visible again or the reduction changes. The response `Date` sets the reference time for
`readAt` and return windows. A 409 notice expires two minutes after receipt.

Only the administrator route adds `endOfTerm` with `state` (`renew`, `change`, `extended`, `cancel` or `unknown`), nullable `quantity` for changed renewal seats and nullable UTC `effectiveDate`. The subscription drawer uses the same cached GET by ID, even when no seats are reported. Explicit scheduled actions take precedence over older next-term instructions. The auto-renew flag does not establish the end-of-term action; the subscription list shows only what a read of this kind stored. Missing or ambiguous instructions give `unknown`. So does an answer for another term than the inventory names, a term the inventory names but that cannot be read in full, and a cached answer followed by a failed read. Only when the inventory names no term at all is the answer shown as it is. A later stored value replaces a cached answer and has no `effectiveDate`.

That `endOfTerm` also carries optional `termDay`, `attemptedAt`, `expiresAt` and `failedAt` (see the rule under Subscription pages). `termDay` is absent when the inventory names no term. `attemptedAt` can be later than `readAt`, which stays the time of the seat figures: a cached answer can be followed by a newer successful or failed read. When a read fails with 404, 409 or 502 and counts as an attempt, the error body of the administrator route adds `attemptedAt` beside `message`. A throttled read or sign-in is not an attempt. A failed read appears as Unknown in the drawer.

Windows are ordered by deadline. Only unexpired windows count, even on a cache hit. Without details, the provider total applies. Missing or invalid information gives `reported: false`, `total: null` and an empty array. A reported zero means no seats can be returned now. These figures are advisory and never restrict a local request.

An inactive subscription or visible Azure plan returns 400, a suspended customer 403 and a missing subscription (including a hidden Azure plan or a row belonging to another customer) 404. Partner Center throttling returns 429 with `Retry-After` when available, renewal in progress 409, a missing provider subscription 404 and other provider failures 502.

## Azure subscriptions and requests

| Page | Method | Route | Access |
|---|---|---|---|
| `/azure` | GET | `/api/v1/customers/{customerId}/azure/subscriptions` | Own active customer, a role that opens Azure, module `azure` |
| `/admin/azure?customerId={customerId}` | GET | `/api/v1/admin/customers/{customerId}/azure/subscriptions` | `Partner.Admin`, active target customer |

The Azure action routes above use the independent `azure` module, including when
licenses are disabled. They can only read or change Azure requests. A known
inventory with no plan allows `azure_plan_create`. An existing plan allows
`azure_subscription_create` with `targetAzureSubscriptionName` (up to 256 characters).
For `cancel`, `suspend` or `reactivate`, send the child subscription ID in
`partnerCenterSubscriptionId`. The server verifies it against the same cached
entitlements used below and records the returned name. Suspension and cancellation require an
active subscription and reactivation requires a suspended one. A plan ID, a
foreign entitlement or an unsupported action is refused with 400. Listing and
deciding stored requests do not read Partner Center.

Partner staff can view the inventory independently of customer portal access.
The existing audited module settings accept `azure` in `customers.allowed_modules`.
It starts off and is independent of `licenses`. The module manifest reports
`comingSoon=false` and `summary.value=null` because opening navigation does not read Partner Center.

The API reads the last successful license inventory on every request.
Microsoft identifies [Azure plans](https://learn.microsoft.com/en-us/partner-center/pricing/azure-promotions)
by `productType.id` and `productType.subType.id` both equal to `Azure`.
Stored snapshots are checked to account for older syncs. Rows without a snapshot
use `is_azure_plan`, excluding legacy `MS-AZR-0145P`. Deleted and `not_returned`
rows are omitted. For each current plan, STYRIMP - Partner Center reads
[Azure entitlements](https://learn.microsoft.com/en-us/partner-center/developer/get-a-list-of-azure-entitlements-for-subscription)
with GET only. Opening either page never triggers a sync or submits a request.

Example response with fictional identifiers

```json
{
  "inventoryReadAt": "2026-12-23T12:15:00Z",
  "inventoryStale": false,
  "plans": [{
    "id": "00000000-0000-4000-8000-000000000001",
    "friendlyName": "Azure plan",
    "status": "active",
    "readAt": "2026-12-27T09:38:00Z",
    "subscriptions": [{
      "id": "00000000-0000-4000-8000-000000000002",
      "friendlyName": "Production",
      "status": "active"
    }]
  }]
}
```

- Before a successful sync, `inventoryReadAt` and `plans` are null. An empty `plans` array means the last successful inventory contains no current plan. `inventoryStale` is true when the last sync failed or the last successful read is more than 48 hours old or dated more than five minutes in the future. Turning Auto-sync off does not make the inventory stale by itself.
- A plan's `friendlyName` and `status` may be null. Its `id` is the parent Partner Center subscription ID. Each child's `id` is the Azure subscription ID. Microsoft describes the [entitlement status as a string](https://learn.microsoft.com/en-us/rest/api/partner-center/azure-spending/get-a-list-of-azure-entitlements-for-a-subscription) without a fixed list of values.
- `readAt` is the UTC time the complete subscription list was read. Only successful lists are cached in API memory for two minutes, keyed by local customer, Partner Center customer, plan and inventory timestamp. Access checks still run on every request. An empty `subscriptions` array means Partner Center confirmed an empty plan.
- Errors use a plain-language `message`. Access denied returns 403, missing customer or plan 404, throttling 429 with `Retry-After` when supplied, and provider or incomplete-response failures 502. An invalid item, inconsistent count, wrong parent, duplicate ID or unusable next page fails the read.

## Security checks

`GET /api/v1/admin/security-checks` requires the exact `Partner.Admin` role (401 without sign-in, 403 without the role).
The response is a read-only, uncached array. Each row has a stable `id`, `name`, `result`, plain-language
`evidence`, UTC `readAt` (start of the reading), `scope`, `nextStep` and a console `destination` key.
The console maps the key to a local link. Results come in order **Action needed**, **Not known**, **Passed**.
No Microsoft requests, credential checks, backup runs or recovery actions are triggered.

| Check IDs | Evidence and action threshold | Destination |
| --- | --- | --- |
| `staff`, `integration`, `customer` | Recorded expiry of each active app secret within 30 days or already past | `clientSecrets` |
| `mail` | Staff or customer notifications enabled without STARTTLS | `notifications` |
| `backup` | Latest host backup unsuccessful, scheduled backups off, or no backup for 48 hours although they are on. Requests refused because the server was busy are skipped if any other run exists. Verification does not prove a restore. | `backups` |
| `recovery` | Access recovery pause or review pending | `recovery` |
| `requests` | Pending requests older than 14 days | `accessRequests` |
| `signins` | Approved accounts with last sign-in over 90 days ago | `accessRequests` |
| `hooks` | Enabled, unexpired webhooks assigned to suspended customers | `webhooks` |
| `idle` | Active API credentials unused for over 90 days, counting from creation if never used | `api` |
| `unlimited` | Active API credentials with no expiry | `api` |

People counts cover matching customer tenants with active status and customer sign-in enabled. People who moved from a guest account to their own account count. People who still use their guest account do not.
They count stored approvals and requests, not effective permissions. Active API credentials exclude revoked and expired ones.
A successful empty inventory has zero findings. Failed reads, missing dates, pending secret changes, future observation
times and readings more than five minutes old give **Not known** for the affected checks. A finding that is already
known stays **Action needed** when other dates are missing. Without a customer sign-in app the `customer` check passes. Reload to read again.

## Partner administrator client secrets

Only the exact token role `Partner.Admin` can use these routes. Customer roles and
`Partner.DeviceOperator` receive 403. Responses are `Cache-Control: no-store`.
There is no endpoint that returns a secret value, prefix, suffix or token.

### GET /api/v1/admin/client-secrets

```json
{
  "rotationEnabled": true,
  "revision": "00000000-0000-0000-0000-000000000000",
  "credentials": [
    {
      "key": "AZURE_AD_CLIENT_SECRET",
      "tenantId": "00000000-0000-0000-0000-000000000001",
      "clientId": "00000000-0000-0000-0000-000000000002",
      "configured": true,
      "source": "environment",
      "expiresAt": null,
      "changedAt": null,
      "expiresSoon": false,
      "expired": false,
      "revision": "00000000-0000-0000-0000-000000000000",
      "installationAvailable": true,
      "unreadable": false
    },
    {
      "key": "PARTNER_CENTER_CLIENT_SECRET",
      "tenantId": "00000000-0000-0000-0000-000000000003",
      "clientId": "00000000-0000-0000-0000-000000000004",
      "configured": true,
      "source": "environment",
      "expiresAt": null,
      "changedAt": null,
      "expiresSoon": false,
      "expired": false,
      "revision": "00000000-0000-0000-0000-000000000000",
      "installationAvailable": true,
      "unreadable": false
    },
    {
      "key": "CUSTOMER_PORTAL_CLIENT_SECRET",
      "tenantId": "00000000-0000-0000-0000-000000000001",
      "clientId": null,
      "configured": false,
      "source": "environment",
      "expiresAt": null,
      "changedAt": null,
      "expiresSoon": false,
      "expired": false,
      "revision": "00000000-0000-0000-0000-000000000000",
      "installationAvailable": false,
      "unreadable": false
    }
  ]
}
```

Overrides use source `override` and UTC `expiresAt`/`changedAt`. `expiresSoon`
is true at or within 30 days before expiry; `expired` is true at or after expiry.
An installation secret uses the expiry recorded for that exact credential, otherwise its optional installation date.
When the secret changes, the API falls back to the corresponding `_EXPIRY` setting.
A missing or invalid setting yields null. A damaged reminder entry yields an unknown date
without affecting credential use. A date by itself never proves acceptance.
Optional `checkedAt` is the UTC time this API process successfully validated the active secret.
It is null without evidence, including after restart. GET never contacts Microsoft.

Use `?access=true` to include the optional `access` object. For the MSP app, `access.staffMembership` is `Member`. Accounts classified as `Guest` or `Unknown` receive 403 before this route runs. `access.staffConfirmedAt` is the latest successful staff check in UTC for the active MSP client, activation and tenant, or null. It can come from another administrator. Future dates are ignored. `access.staffConfirmationCurrent` is true only for the last seven days.

After successful `POST /api/auth/sync-login`, an exact `Partner.Admin` with the MSP tenant, one `acct=0`, no foreign identity provider and a token issued in the last ten minutes (five minutes of clock difference allowed) confirms the check. A renewed token of an open session counts, because Microsoft issues it with the current role and claim. The API records `staff_membership.confirmed` with result `success` at most once per UTC day per activation and tenant. An app change creates a new generation used as the event target ID. Installation-era events have a null target ID. Detail contains only the configured `clientId` and `tenantId` as lower-case GUIDs. Recording this event never grants access. A failure to record it does not block sign-in.

The other nullable UTC timestamps are
`inventory` (latest successful license sync or newest stored device sync time), `costs` (last successful Azure cost sync)
and `customer` (last customer organisation sign-in). The console shows this session’s actual
STYRIMP - MSP sign-in separately. An empty device inventory contributes no time.
The API returns stored access times even if they predate a change. The console hides
times older than `changedAt` after replacement, a Customer Portal app switch or a
return to installation values. Removing an override in the console or via SSH
(including clear-all) records the return time in the encrypted file. Correcting a
date preserves this time. An installation credential without a recorded return
has null `changedAt`. Manual environment edits do not record a switch time, and
an older writer or damaged activation entry can lose it. In these cases the last
access shown may belong to a previous credential.

Rotation is disabled when both runtime settings
are absent; partial/invalid configuration fails closed.

Each entry includes the non-secret active `clientId` and configured `tenantId`, or null if unavailable. Customer Portal uses the partner home tenant. The example IDs above are synthetic. Each entry has `revision`, `installationAvailable` and `unreadable`. Always use the **entry** revision for an edit. It covers installation values and the relevant replacement snapshot. It also covers the original credential file while that file supplies the active app. The top-level revision remains the original staff file edit token. A stale request returns 409 before provider validation.

The optional `replacement` object includes `state` (`none`, `prepared`, `active`, `finished` or `unreadable`) and nullable `preparedId`, `preparedExpiry`, `preparedAt` and `previousId`. Dates are UTC. A missing object means there is no replacement. `replacement.originalUnreadable` reports a damaged original file separately. An active replacement remains usable for checks, rotation, expiry corrections, going back and finishing. An unreadable shared replacement file disables Partner Center and Customer Portal until recovery. The independent MSP file disables only staff sign-in and staff tokens if unreadable. The original staff and customer files remain separate. Use the original encryption key, restore a backup or see [SSH recovery](INSTALL.md#recover-over-ssh-when-sign-in-is-unavailable).

### POST /api/v1/admin/client-secrets/{key}/app/{step}

Exact `Partner.Admin` only. The console requires a same-origin request. Keys are `AZURE_AD_CLIENT_SECRET`, `PARTNER_CENTER_CLIENT_SECRET` and `CUSTOMER_PORTAL_CLIENT_SECRET`. For the six steps below, each request requires a JSON object with `expectedRevision` from the entry. Only `prepare` takes additional fields. Unknown, missing and duplicate fields are rejected. The maximum is 32 KiB for preparation and 4 KiB for other steps.

| Step | Effect |
| --- | --- |
| `prepare` | Also send a new `clientId` (UUID), write-only `value` (up to 8,192 characters) and future UTC `expiresAt`. Checks the pair in the configured tenant. Keeps the current app active, saves the checked pair encrypted and returns impact. The ID must differ from other original, current, previous and prepared apps. For the staff and Partner Center keys, the original client ID of the same app is also refused once it was replaced (400 `CREDENTIAL_CLIENT_ID_INVALID`). Recovery over SSH returns to it. |
| `review` | Refreshes impact for a prepared change or for going back. Records `client_secret.reviewed` without checking credentials. |
| `discard` | Removes the preparation. |
| `switch` | Rechecks the prepared pair, saves the exact previous pair and activates the new one. |
| `back` | Checks the previous pair and restores it. A failed check leaves the current pair active. Only SSH can skip this check. |
| `finish` | Keeps the new pair and removes the previous pair from replacement storage. |

Success returns `{ settings, impact }` with the same metadata as GET in `settings`. Only `prepare` and `review` return a non-null `impact`. Customer Portal reports `customers` with sign-in enabled and `approved` people matched to their customer tenant. Partner Center reports total `customers`, running `deviceOperations`, which block the switch, `unknownDeviceOperations`, which do not, and the boolean sync settings `costs` and `invoices`. Inapplicable fields are null. A failed count fails the request.

For MSP, impact includes the number of staff accounts in the partner directory (`staff`). `recentSignIns` is null because profile changes do not count sign-ins. Replacement status also includes nullable UTC `previousExpiry`, `confirmBy`, `provenUntil` (only for the person who passed) and a safe `trialError`. These two additional steps use the same path, require the active administrator bearer and return `Cache-Control: no-store`. They are called by the web server only.

- `trial` takes `{ expectedRevision }` and returns `{ ticket, target, clientId, expiresAt }` once. The ticket is random, single-use, valid for 15 minutes and bound to the partner directory, the administrator’s object ID, target (`prepared` or `previous`) and exact pair. Starting another trial replaces the ticket and any proof.
- `trial-result` takes up to 64 KiB of strict JSON with `ticket` and either `token` (the proposed app’s delegated access token) or `error` (`Microsoft` or `Refresh`). It returns `{ passed, message }`. A failed trial consumes the ticket and leaves the active pair unchanged. A replay, stale revision, wrong administrator or changed target returns 409. Never use the trial token as a bearer.

On the web server, same-origin `POST /api/msp-app-trial` takes the revision and returns the Microsoft URL. The existing `GET /api/auth/callback/azure-ad` recognises the encrypted trial state and separate ticket cookie. It uses PKCE and a nonce, requires a refresh token and creates no session. The API checks signature, lifetime, tenant issuer, one audience (client ID or its `api://` URI), client, tenant, same person, member evidence, exact administrator role, delegated scope and issue time. The proposed secret is checked again. The only accepted staff bearer audience is the active app.

MSP impact lists partner-directory profiles with app-specific keys in `legacyStaff` for eligible staff and the optional `restrictedLegacyStaff` for restricted or customer-linked records, with display names or fallback email addresses only. During an unconfirmed switch, `GET /api/v1/me` and `GET /api/me` include the UTC deadline in `staffAppConfirmBy` for staff. Otherwise the value is null.

MSP `switch` and `back` require proof from the same administrator within 15 minutes. Both end staff sessions and record fresh membership and cutover evidence. A forward switch also requires a successful administrator sign-in through the staff callback within 30 minutes. Renewing a session alone cannot confirm the switch. Until then, updates (409 `UPDATE_MSP_BUSY`), finish and further console app changes are blocked. The API tries to restore the previous pair automatically after the deadline, including at startup. Until that return is published, staff sign-in and existing staff sessions are unavailable and the API rejects staff bearer tokens for both apps with 401. Customer sign-in and sessions remain available. Conflicts include `APP_TRIAL_REQUIRED`, `APP_TRIAL_EXPIRED`, `APP_TRIAL_OTHER_PERSON` and `APP_SWITCH_UNCONFIRMED`. Audit phases include `trial_started`, `trial_passed`, `trial_failed`, `confirmed` and `reverted_unconfirmed`. Tickets and token values never appear in audit detail.

Customer Portal checks an app token for Graph. Changing apps invalidates customer sessions and requires consent for the new app. Approvals and roles stay in place. Partner Center checks a token and a small customer read, plus a Graph token if costs or invoices are on. Device write rights and customer consent remain unverified. Partner Center `switch` and `back` recheck for running device operations under the writer lock immediately before publication. Unfinished moves and automatically tracked uploads block the change. Upload and removal requests without an outcome also block it for one hour. A removal starts no further device after 30 minutes and reports the rest as `not_attempted`. Every request, including the wait for a token, ends after 20 minutes. So nothing can still be sending after that hour. Older unresolved requests, manual and legacy imports and unconfirmed results are reported as unknown and do not block a switch. Lock contention returns 409 and leaves the current app unchanged. SSH `force-back` and clear commands report the counts and proceed even if work is running.

Changes use the encrypted pending journal protocol and `client_secret` audit phases. The audit reason names the step. Step messages omit client and tenant IDs. No secret or token is returned. Failure codes follow PUT below, with 409 also for an invalid transition, a pending device operation or trying to apply installation credentials to another app. After an unconfirmed change reload settings before retrying.

### POST /api/v1/admin/client-secrets/{key}/check

Send only `expectedRevision` as JSON (4 KiB maximum). With encrypted storage enabled,
the API checks the active secret with Microsoft using the replacement validator.
Success returns metadata with the same revision. The check never publishes a file.
The audit records `client_secret.checked` or `client_secret.validation_failed`.
A stale revision returns 409. Each API process permits one attempt per app per minute.
Further attempts return 429 with `Retry-After`. Other errors match replacement.

### PUT /api/v1/admin/client-secrets/{key}

`key` must be `AZURE_AD_CLIENT_SECRET`, `PARTNER_CENTER_CLIENT_SECRET` or `CUSTOMER_PORTAL_CLIENT_SECRET`.
Only STYRIMP - Customer Portal requires `clientId`, a non-empty GUID distinct from both other IDs. After first setup it must match the current app. Use the app steps above to change IDs.
The API validates that pair in the partner home tenant with the Graph `.default` scope.
JSON fields: `value` (write-only string, at most 8,192 characters), `expiresAt`
(future UTC timestamp copied from Entra), `expectedRevision` (UUID from GET).
The body is bounded to 32 KiB. Success returns the same metadata shape as GET
with a new revision; no secret is returned.

Token acquisition validates the configured tenant/application before publication.
It does not create/revoke Entra credentials, change staff or integration IDs or prove all downstream
permissions. Validation or prepare-audit failure leaves the active revision
unchanged. Publication is atomic and serialized; stale revisions return 409.
Interrupted prepared changes are reconciled against audit history.

Errors contain `code` and a plain-language `message`: 400 invalid key/value/expiry
or JSON, or a rejected replacement secret; 401 unauthenticated; 403 wrong role; 409 stale revision; 413 oversized body;
415 non-JSON; 429 provider throttling (with `Retry-After`); 502 provider validation
failure; 503 unavailable store, audit/database, or unconfirmed publication.
No raw provider reply is returned.

### Correct expiry or return to an installation secret

Use the same exact role, same-origin console proxy and key.
Each POST accepts up to 4 KiB of JSON. Unknown, missing and duplicate fields
are refused. Success returns the same metadata as GET with a fresh revision.

- `POST /api/v1/admin/client-secrets/{key}/expiry` takes `expectedRevision`
  and `expiresAt`. A saved override requires a future date. Installation secrets also accept a past date to report expiry. It changes only the recorded expiry, preserving
  the value and replacement time. The console converts DD.MM.YYYY to the last
  millisecond of that day in Vienna, including daylight saving changes.
- `POST /api/v1/admin/client-secrets/{key}/installation` takes only
  `expectedRevision`. It validates the installation value using the same token
  acquisition as a replacement before removing that override. A missing or
  rejected credential leaves the current revision intact. For STYRIMP - Customer Portal only, when
  `installationAvailable` is false, this action removes the app and disables customer
  organisation sign-in. Approvals and roles remain stored. An `unreadable` STYRIMP - Customer Portal registration
  is discarded without validation, using the revision returned by GET. The staff file is
  never touched. Other actions on an unreadable entry return 503.

Secret checks, rotation and expiry corrections always use the current app, including after finishing a replacement. The installation action returns 409 while a change is prepared or a replacement pair is in use. A different installation client ID returns 409 `APP_REPLACEMENT_REQUIRED`. Use the app replacement steps to change IDs. Both use the same encrypted journal, actor and audit phases as replacement.
A stale revision or switching back without an override returns 409. SSH recovery remains separate.

Rejected replacements read only the structured numeric AADSTS `error_codes`
field. AADSTS7000215 explains that admins must paste the secret **Value**, not
the Secret ID; AADSTS7000222 explains expiry; AADSTS700016 identifies the
configured application and tenant; AADSTS90002/900023 identify the configured
tenant. These use code `CREDENTIAL_VALIDATION_FAILED` and status 400. Other,
missing or malformed codes keep the generic rejection message. Provider reply
bodies, descriptions, secret values and tokens are never returned, logged or
persisted by validation.

## Partner setup

`GET /api/v1/admin/setup` requires exact `Partner.Admin` (403 otherwise). The response is
`no-store`. This read never contacts Microsoft or starts a backup. Each check returns
true for recorded evidence, false for an open step and null when its source could not be read.

| Field | Evidence |
| --- | --- |
| `connected` | Successful Partner Center discovery in this API process, stored tenant verification or successful inventory sync |
| `customer` | At least one customer exists |
| `synced` | At least one customer has a successful sync for each permitted inventory. Devices use the device sync and Licenses and Azure share the subscription sync |
| `prices` | An active price list with rows |
| `backup` | The host lists at least one verified backup, whatever its age |
| `configured` | STYRIMP - Customer Portal is configured |
| `missingExpiry` | True if any known configured app lacks an expiry date. Otherwise null if any store is unreadable or the check fails, false if all dates are accounted for. |
| `signIn` | STYRIMP - Customer Portal is configured and sign-in is enabled for an active customer |
| `approved` | At least one approved customer identity |

The checklist closes when `connected`, `customer`, `synced` and `backup` are true and no expiry date is known to be missing.
Sign-in settings describe configuration only. Access holds and role checks still apply.

The response also has an optional object `first`. It never changes when the checklist closes. Clients must treat a
missing `first` (an older API) or a missing or null field as unknown.

| Field | Evidence |
| --- | --- |
| `first.jobsEnabled` | Whether this installation runs background jobs. When false, nothing starts by itself |
| `first.modulesChosen` | A customer has more than the default Devices module, or somebody changed a module list. A recorded decision, not a review |
| `first.pendingRequests` | Requests from people waiting for approval at active customers |
| `first.activeCustomers` | Active customers of the whole installation, whichever customer a page shows. Null if it could not be read |
| `first.backupEnabled` | The daily backup schedule on the host is on. Null if the host did not answer |
| `first.sync` | Null if it could not be read, and also null once setup is finished, unless the request has `?sync=<customerId>` (the customer page uses it after an add). Otherwise `state`, `reason`, `customerId`, `customerName`, `startedAt` and `waitUntil` |

`first.modulesChosen` and `first.sync` are read from the audit history, which has no index. They are skipped (null) while
every required step is known to be done, so a finished installation pays nothing for them on every Overview load.

`first.sync` describes only the customer the first read was queued for (`customerId`, with its `customerName`). A success of another
customer never counts, and a client shows the state only together with that customer. `state` is `none` before the first read was
started, `done` when that customer has the evidence for each area that is on, `stalled` for a read that cannot happen or has no
result (`reason` is `jobs-off`; `nothing-on` for no sync switch left on; `unconfirmed` when the attempt left no outcome event
and a minute has passed, so it is not known whether the jobs were queued; or `late` for no result 30 minutes after the jobs were
queued), `waiting` while Partner Center asked this API process to wait (`waitUntil` then holds the time), `failed` after a failed
read that no later success followed or as soon as the attempt recorded that not every job was queued (`reason` is then `not-queued`), and
`queued` otherwise, for the first minute without an outcome event and then for at most 30 minutes after the `queued` event.
Evidence of the customer comes first, then what stops the read, the wait, a failure, the recorded refusal to queue and the
unconfirmed state. While that customer is suspended and has no complete read, `state` is `none`. The wait is held in memory by this process, so a restart forgets it.

After `POST /api/admin/customers` saved the **first** customer of an installation, the API queues the existing
read-only jobs through Hangfire, without changing their signatures or calling anything else: the device sync when Devices
is on and its sync switch is on, and the license sync when Licenses is on and its sync switch is on. This is attempted **once per
installation** and never repeated. The database and Hangfire are two stores, so there is no exactly-once promise either. The
audit event `setup.first_sync.started` is committed first, under a PostgreSQL advisory lock, so two administrators adding customers
at the same moment decide once. The jobs are queued after it, and an outcome event records the result: `setup.first_sync.queued`,
or `setup.first_sync.not_queued` with result `failure` and no error text when at least one job was refused. The detail names the
jobs that were queued, and one refused job does not stop the other. A marker always means that the
attempt was made, whatever its outcome. If it did not work, the regular hourly sync reads the customer anyway, and the customer
page offers **Sync now**. Nothing is queued or recorded while background jobs are off, when the customer is not active, when an
earlier customer exists, or when no module is on. Nothing here can fail the add, and the add response is unchanged. Sync reads
only. Nothing is written to Partner Center.

## Customer access recovery

The following routes under `/api/v1/admin/access-recovery` always require exact
`Partner.Admin` and return `Cache-Control: no-store`. They also cover historical guest records
when customer sign-in is disabled.

- `GET` reads the review without changing access. The response includes `state`
  (`none`, `held` or `waiting` for a record write), nullable `since` and `reason`,
  `recordApplied`, `needsCheck`, `unmatched`, `total`, `revision` and `customers`.
  Each paused customer includes its ID, name, tenant ID, status, sign-in setting,
  allowed and disabled modules, people with roles and guest restrictions, guest
  accounts with nullable `suspendedAt` and a `fingerprint`. These guest records grant no access.
- `GET /status` returns only `{ accessPaused }` for Overview, independently of other
  alerts. A null value means the state could not be checked.
- `POST /check` with `{ revision, fingerprints: [] }` when `needsCheck` is true
  checks the local record, applies restrictions or retries a pending write.
  A trusted replacement file can only be supplied on the server.
- `POST /open/{tenantId}` with `{ revision, fingerprints: [fingerprint] }` lifts
  the reviewed customer's pause. `POST /open-all` requires the same body with
  every paused customer's fingerprint exactly once, an applied record and no
  unmatched entries. With no customers, an empty fingerprint list can lift a
  general pause under the same conditions. Suspensions, revocations and sign-in
  settings remain in force.

Successful changes return the current review and record the actor in the audit.
A single opening records the customer ID. A check that does not start a pause
records `access.checked`. Refusals return 409 with `REVIEW_CHANGED`,
`RECORD_NOT_APPLIED`, `UNMATCHED_ENTRIES` or `NOT_PAUSED`. Read again before
confirming. A saved
change whose access record could not be written returns 503 with
`ACCESS_WRITE_FAILED`. Customers stay out until the record can be written.

## Attention

- `GET /api/v1/customers/{customerId}/attention` reads one customer. Requires authentication and customer scope. Partner staff may read the customer in view. An unknown customer returns 404.
- `GET /api/v1/admin/attention` reads all customers. Only Partner.Admin and Partner.DeviceOperator may use it. Only exact Partner.Admin receives `staffCheckRequired: true` while the configured MSP app and tenant have no staff confirmation, or while an update is ready and the latest confirmation is older than seven days. During a recovery pause only exact Partner.Admin receives the additional flag `accessPaused: true`. The flag is null if the check failed. Both values survive a failure of the other alerts in the 500 response.

Both return `{ readAt, updateVersion, customers }`. `updateVersion` is a STYRIMP release ready to review, only for the exact role Partner.Admin and otherwise null. The UTC `readAt` is when STYRIMP read the database. Neither route calls Microsoft.
Each customer has `id`, `name`, `status`, `licenses`, `azureRequests` and `devices`. Customer users receive null for areas outside their role or disabled for their organisation. `Partner.DeviceOperator` receives null for `licenses` and `azureRequests`. Partner administrators see the full Orders counts in `licenses` for active customers regardless of portal settings. For inactive customers, request counts are zero and newest request timestamps are null in both sections. The devices section still requires the Autopilot module.

- `licenses` contains `licensesSyncEnabled`, `licensesLastSyncStatus`, `licensesLastSyncSuccessAt`, `hasSubscriptions`, `suspended` (subscription count) and `waiting` (including legacy waiting states). `approved` counts approved requests for partner staff. `toOrder` counts those actionable by exact Partner.Admin and is zero for other roles. Both counts are zero for customer users. Overview and alerts use the last complete sync, including a manual one. `syncPaused` is true while the scheduled sync leaves the customer out because Licenses is not permitted or the customer is not active. While paused, stored alerts keep their dates without a scheduled sync warning. Partner Overview still prompts for the first subscription sync of an active Azure-only customer. The first-sync prompt stays visible even if a failed attempt is silenced. The customer portal omits scheduling details and first-sync prompts.
- `licenses.inventoryState` describes the snapshot at `readAt`. It is `failed` after a failed attempt, `unchecked` for a missing or future success time, `stale` after six elapsed hours, or `current` otherwise. Exactly six hours still counts as current. `licensesSyncEnabled` and `syncPaused` describe scheduling separately. Subscription alerts use rows seen in the last complete sync. When the success time is missing or in the future, stored counts and keys remain visible as unchecked. A later complete sync removes conditions it disproves.
- The console groups alerts by customer ID, most urgent visible condition first. Stored suspensions, term ends and return deadlines keep their own IDs and priority when the inventory ages or a sync fails. One separate sync warning per customer covers any windows without reliable dates. Silencing it leaves the dated alerts visible. Turning off Auto-sync alone raises no warning for an empty inventory. A page left open past the six-hour mark asks for a reload because it cannot know whether a later sync ran.
- `licenses` also contains `suspendedIds` (subscription IDs), `newestWaitingAt` (creation of the newest waiting request) and, for partner staff, `newestApprovedAt` (last change of the newest approved request). They let the console tell a new condition from the one it replaced. `azureRequests` contains `newestWaitingAt` as well.
- `licenses.differingRequestIds` lists completed requests whose last check differed from Partner Center for partner administrators. `licenses.oldestDifferenceAt` is the earliest of those check times, or null when no difference is recorded or any time is missing, invalid or in the future. Both fields are null for customer users. A later sync can precede the next request check.
- `licenses.renewals` is null for customer users. For partner administrators it contains `dueSoon`, `due`, `needsReview`,
  `newestAt` (last change of these requests) and `nextDate` (earliest date still ahead). It includes requests
  awaiting approval as well as approved ones. These never enter `toOrder`.
- `licenses.endingKeys` and `licenses.renewingKeys` list `{Partner Center subscription ID}:{end day, yyyy-MM-dd}` for active customers and active subscriptions, excluding Azure plans. Both include today through day 30 inclusive in Europe/Vienna. `ending` means auto-renew off and calls for a check, without predicting cancellation. `renewing` means auto-renew on and a known term longer than one month (ISO years or months), regardless of billing cycle. Unknown and unlimited dates produce neither alert. The keys distinguish a changed group, or the next term of the same subscription, from a silenced alert.
- `licenses.termEnds` is null for customer users and other than `Partner.Admin`. For partner administrators it lists `{ key, subscriptionId, state, quantity, readAt, attemptedAt, expiresAt, termDay }` for the keys in `endingKeys` and `renewingKeys` whose stored end of term is usable: not expired, for the current term and not followed by a failed or unsaved read. `subscriptionId` is the local subscription row. A key without an entry is unknown. A newer read on the same page replaces the entry by the end-of-term rule under Subscription pages. It does not change any alert ID.
- `licenses.returnWindows` is optional and only for partner staff with access to licenses whose role is exactly `Partner.Admin` (casing included). Customer users, `Partner.DeviceOperator` and other spellings receive null. It is null too when nothing closes soon, and for an inactive customer. For active customers, partner administrators retain stored deadlines even when the customer lacks permission for Licenses or Auto-sync is off. The object is `{ syncNeeded, count, closing, syncedAt }` for active subscriptions whose stored `cancellationAllowedUntilDate` lies after `readAt` and no later than 48 hours after it. The comparison uses UTC instants. A deadline exactly at `readAt` is closed, one exactly 48 hours ahead is included. `closing` lists `{ id, until, name }` (Partner Center subscription ID, UTC deadline and the subscription's display name, at most 120 characters) with the nearest deadline first. Azure plans and legacy subscriptions appear only when Microsoft stored a date. The windows and the customer's sync time are read in one statement and only rows saved by that sync count, so a sync running in parallel cannot mix old and new data. `syncedAt` is the time of that sync. The 48 hours limit how far ahead the deadline can be. A complete sync of any age supplies `closing` until the deadline passes, even after a later attempt failed. For an unconfirmed deadline, the console shows the inventory time and directs staff to sync before acting. The Subscriptions filter and export still require a sync within 48 hours. For a sync in the future, only the calendar day is checked for possible deadlines. Then `syncNeeded` is true, `closing` is empty and `count` is an upper bound. No open window is claimed. The date says until when Microsoft allows a cancellation or seat reduction, never how many seats can be returned. The keys `id` and `until` distinguish a changed set from a silenced alert. The console merges `syncNeeded` into the customer's existing sync alert.
- `azureRequests` contains `waiting` and `toOrder` for customer users with only Azure enabled, counting Azure requests alone. Otherwise it is null to avoid double counting.
- `devices` contains `automatic` (whether automatic device sync is on), `syncedAt` (latest stored device sync, including the last success event for an empty inventory, flagged after 48 hours while automatic sync is on) and `unidentified` (devices without a hash, product ID or complete serial/manufacturer/model). Without a snapshot there is no confirmation of an empty live inventory.

A failed database read returns 500. The UI distinguishes a failed read from an empty list.

### Personal alert preferences

Every supported customer and partner role, including `Partner.DeviceOperator`,
can use `/api/v1/attention/silenced`. The API takes the user ID from the resolved
request context. The proxy checks the origin for both changes. Responses use
`Cache-Control: no-store`. All successful calls return the active list, an array
of `{ alertId, until }` with timestamps in UTC.

- GET reads only the signed-in user's unexpired preferences.
- PUT accepts `{ alertId, until }`. Null or omitted `until` keeps the alert silent
  until its condition ID changes. A timestamp must be in the future and at most
  seven days ahead. A JSON array of 1–200 distinct entries imports old browser
  preferences without overriding active choices made on another device.
- DELETE accepts `{ alertId }` and restores that alert for the signed-in user.

IDs are 1–512 ASCII characters, starting with a letter or digit. Later characters
can also be spaces, colons, periods, commas, hyphens, underscores or plus signs.
Invalid input returns 400 and a body above 128 KiB returns 413. Writes remove
expired rows, then the oldest entries above 200 per user. Changes are audited
and excluded from customer Activity. The console keeps transient read errors
visible and removes the old per-user browser key only after a successful sync.

## Customer request notifications

The page, Next proxy and API require the exact role `Partner.Admin`. The proxy
requires same-origin POSTs. Responses use `Cache-Control: no-store`. Use JSON.

- `GET /api/v1/admin/notifications` returns the editable settings below plus
  `passwordPresent`, nullable `passwordChangedAt`, `configured`, nullable
  `setupMessage`, `jobsEnabled`, nullable `nextTestAt` and nullable `lastDelivery`.
  Configured means the saved settings are usable locally. The test checks SMTP.
  The latest staff delivery or test reports `status` (waiting, sent or failed), nullable
  `reason`, `at` (UTC), `test` (boolean), `sent` and `total` recipient counts.
  Sent requires confirmed SMTP acceptance for all recipients. `requestDeliveries`
  lists the five most recent staff batches (access, license, Azure or license reminders), newest first. Nullable
  `lastTest` reports the latest test separately. Both use the same delivery fields.
  These counts and `lastDelivery` exclude customer updates. Staff mail needs
  `enabled`, saved recipients, `configured` and `jobsEnabled`. `revision` is an
  opaque name for the settings that the POST below replaces. Additional fields
  are `customerEnabled`, `brandName`, `brandColor`, `brandFooter`, `logoPresent`
  and `customerDeliveries`. The last field contains up to five recent decision
  deliveries, newest first, with only `status` and `at`.
- `POST /api/v1/admin/notifications` replaces `enabled` (boolean), `recipients`
  (0–20 distinct email addresses, ignoring case), `host`, `port` (1–65535),
  `security` (starttls or none), `from` (sender address) and `username` (empty
  for an anonymous relay). Empty host and sender leave mail unconfigured.
  Optional write-only `password` (1–1024 characters) sets or replaces it.
  Omit to keep it. Send `removePassword: true` alone alongside the editable fields
  to remove it. Host, port, security and username changes require re-entry while
  a password is stored. Credentials require STARTTLS. This endpoint preserves
  customer mail and branding settings and returns the GET shape. Optional
  `revision` from the last GET or save refuses the change with 409
  `SETTINGS_CHANGED`, and stores nothing, if those settings have changed since.
  Without it the settings are replaced as sent.
  GET also returns `renewalReminders` and `returnWindowReminders` (booleans,
  both initially false) and `renewalLeadDays` (integer 8–60, initially 30).
  POST accepts these fields and preserves omitted settings. An out-of-range
  lead returns 400 `INVALID_LEAD_DAYS`. Both reminders require `enabled`.
- `GET /api/v1/admin/notifications/license-reminders/{customerId}/{subscriptionId}`
  uses the local subscription row ID. It lists recorded deadlines matching the
  current dates, one per occurrence, with `noticeId`, `returnWindow`, `occurrence`
  (inclusive YYYY-MM-DD or exact UTC return deadline), nullable `dismissedAt`
  and `canRestore`. No recorded deadline gives an empty array.
- POST to the same URL with `{ noticeId, dismiss }` (UUID and boolean) dismisses
  all stages for that occurrence for all staff or restores them within 30 days.
  Returns the updated list. A missing or mismatched subscription or deadline
  returns 404. A repeated change or expired restore returns 409. Both operations
  require the exact role `Partner.Admin` and are audited.
- `POST /api/v1/admin/notifications/branding` saves `customerEnabled` (boolean),
  `brandName` (up to 60 characters), `brandFooter` (up to 300) and `brandColor`
  (empty or `#RRGGBB`). All four are required. Text must have no controls or
  line breaks. Empty values select the defaults. Optional `brandLogo` is a
  base64-encoded PNG up to 256 KiB and 1200 × 400 pixels. Omitting it keeps
  the saved image. Use `removeLogo: true` without an image to reset the logo.
  The response matches GET. Changes affect staff, customer and test emails.
- `POST /api/v1/admin/notifications/preview` accepts the same body and renders
  `{ subject, html }` with the proposed branding and an embedded image. The
  sandboxed preview saves nothing, queues nothing and does not contact SMTP.
  Append `?sample=license` for a fictional license digest with both deadline types.
- `POST /api/v1/admin/notifications/test` with `{}` queues a test for all saved
  recipients even when automatic notifications are off. Returns 202 with
  `nextTestAt` and the waiting `lastDelivery`. The limit is one accepted test per installation per 30 seconds.

Errors contain `code` and `message`. Invalid fields return 400, insufficient
rights 403, missing setup or required password re-entry 409, oversized settings
413 (384 KiB for branding and preview, 32 KiB otherwise), wrong media type 415 and rate limiting 429 with `Retry-After`.
Settings changes, tests and delivery outcomes are administrator-only activity
with destination `notifications`. Audits use changed field names and counts.
Neither password nor ciphertext is returned, logged or included in audit details.

At minute 50 each hour UTC, staff license reminders queue up to 20 new
deadlines per saved recipient in one digest across eligible customers. The earliest
come first. Overflow remains unrecorded for the next check. One additional
deferred batch can resume per check. The batch with the nearest ready deadline
goes first. Term reminders use the lead setting,
then 7, 1 and 0 Vienna calendar days before term end. Return reminders use 48
and 24 elapsed hours. Only the most urgent current stage is queued. A changed
action or lead does not repeat a stage. Open renewal requests have their own
reminders and exclude the term from the digest. The sender checks each stage,
inventory, dismissal, settings and recipient again on each attempt. A busy customer
leaves the digest queued for the next worker run. Failed or stale inventory, a
disabled reminder or a shorter lead can defer some or all deadlines. Deferred
deliveries report `waiting` with a reason. The reason indicates when staff
notifications or the relevant reminders are off. Deferred deliveries keep the
remaining recipients and SMTP attempt counts. The verified part goes out
separately. STYRIMP audits skips, deferrals and resumptions. It retires obsolete
deliveries without counting them as sent, failed or a test. No prices or request
notes appear in the digest.

Customer license and Azure requests snapshot enabled recipients in the request
transaction. Partner requests never queue mail. The separate `customerEnabled`
switch defaults to false. On partner approval, rejection or manual completion,
the decision transaction snapshots the decision and the same customer's
requester mailbox. A missing or invalid mailbox skips delivery. Automatic
approval, withdrawal and deletion do not queue updates. Decision audit detail
records `customerMailQueued` without the address. Mail uses the note for that
decision, even after a later transition. It omits prices and staff identity.
The link is `/orders?requestId={actionId}` on the same origin as staff links.

Partner customer detail (`GET /api/admin/customers/{customerId}`) and the role
change response add `hasContactEmail` (usable mailbox) and `requestUpdatesEnabled`
(installation switch) to each user. The contact address remains private.

A recurring worker claims each
delivery separately. Temporary failures get up to three attempts. Unconfirmed
acceptance ends in failure with no automatic resend.
Azure messages name the requested subscription where applicable. Request links
open the corresponding Orders row using the configured external HTTPS host
when available, otherwise `STYRIMP_PUBLIC_URL`. Customer messages use the
customer HTTPS host instead when configured.

## Connection status

`GET /api/v1/admin/connection-status` requires the exact role `Partner.Admin` and returns
`Cache-Control: no-store`. The report covers the installation and all customers, regardless
of the customer selected in the console. It reads saved results and checks the certificate
served by the local Caddy listener with a five-second timeout. The credential store
opens the active configuration in memory and supplies expiry metadata only. The route
does not contact providers, start jobs, send mail or reconcile pending changes.

The response is `{readAt, rows}`. Each row has `name`, `destination` and `status`.
The console maps the destination to a local page. Values are `general`, `customers`,
`usage`, `invoices`, `accounting`, `flytimp`, `notifications`, `webhooks`, `backups`,
`certificate` and `clientSecrets`.

- `status.state` is one of `Needs attention`, `Not verified`, `Waiting`, `Working`
  or `Off`, in that display order. Each status has a plain `reason` and `nextStep`.
  A failed read leaves the other rows available. The row shows `Not verified` and the
  status reader logs only the row name and exception type. A credential that the
  store reports as unreadable needs attention. A pending change shows `Waiting`.
- `lastSuccessAt` and `expiresAt` are nullable UTC timestamps. A worker heartbeat,
  verified backup, local certificate check, accounting check or invoice download
  can supply the last success. A recorded secret expiry proves only the date. The report does
  not check whether the app can sign in.
- For devices, licenses, FLYTIMP and webhooks, `total` counts active customers with
  the respective module, active linked customers or receivers in scope. Webhooks
  exclude suspended customers and manually disabled receivers. A receiver disabled
  by HTTP 410 remains visible while there is evidence for its current revision.
  Tests and deliveries from before the latest secret rotation do not count as success. `affectedCount`
  counts entries needing attention, unverified or waiting. `affected` lists up to eight
  of them with local customer `name` and `reason`, most urgent first. A receiver for
  all customers is labelled accordingly. The last success is the newest in the group,
  so it can belong to a different customer from the one with a problem. The three
  aggregate fields are null when unavailable or inapplicable.

Microsoft invoices whose lines do not add up to the listed amount give the status
`Not verified` (or keep `Needs attention` beside a failure), with their number and up to three
differences with their currency. An invoice without a difference is counted only. No account, tenant, receiver, deployment or invoice
identifiers, provider messages, addresses, other invoice amounts or usage costs are included. See [Connection status](INSTALL.md#connection-status)
for the freshness rules and follow-up checks.

## Partner administrator general settings

`GET /api/v1/admin/general` and `POST /api/v1/admin/general` require the exact
`Partner.Admin` role. Responses use `Cache-Control: no-store`. The console proxy
checks the origin before forwarding a POST.

GET returns `values` (the confirmed external and customer DNS names and the API's
effective device and worker flags), `consoleAddress`, `version`, `dnsNames` from
the listener, `automatic` for internal TLS, `revision`, `pending`, `recovering` and `lastResult`. The address,
version, DNS list and last result can be null. A null revision means the host
service is unavailable. During a restart, wait for `pending` to clear before
relying on the new values. The last result contains `requestId` and `state`
(`applied`, `restored`, `busy`, `changed`, `customerDns` or `certificate`).
The last two report that a new customer name does not resolve or that the
certificate does not cover the console and customer names. The host then
changes nothing.

POST sends settings as JSON, with a 4 KiB limit. For example,

```json
{
  "revision": "00000000-0000-0000-0000-000000000001",
  "values": {
    "externalHostname": "access.example.test",
    "customerHostname": "customers.example.test",
    "deviceChanges": false,
    "backgroundJobs": true
  },
  "confirmDeviceChanges": false
}
```

Use the revision returned by GET. Set `confirmDeviceChanges` to true only
when switching device changes from off to on. Use a lowercase DNS name
for each optional host, distinct from each other and the console. An empty
string removes the name. Omitting `customerHostname` keeps its previous value.
On the customer host Caddy returns 404 for `/msp`, `/admin`, both admin API
prefixes, integration and platform certificate endpoints. Unknown or
duplicate fields are refused. There is no license purchase setting.
A 202 response contains the new `requestId` (UUID). Poll GET through temporary
connection failures and match the result by ID. The host checks for unfinished
work again before changing anything. A restored result means the old settings
passed readiness. While `recovering`, the host is retrying recovery.
Actions `settings.requested` and `settings.outcome` retain the administrator
as actor. Errors include 400 invalid settings, 401 signed out, 403 role or
origin, 409 busy or stale revision, 413 size, 415 content type and 503
maintenance or unavailable host, database or audit.

## Partner administrator backups

`GET /api/v1/admin/backups` and `POST /api/v1/admin/backups` require exact
`Partner.Admin` and return `Cache-Control: no-store`. The console checks the
origin of POST requests. The API has no access to the backup files.

GET returns `revision` (UUID), `values`, `pending`, `freeBytes`, `lowSpace`,
`total` and `backups` (newest 200 sets, each with `at`, `sizeBytes` and
`verified`). `lastRun` describes the latest scheduled or console backup.
`lastResult` describes the last console request, including a settings change.
Each is null until recorded, then contains `requestId`, `at` and `state`
(`saved`, `verified`, `busy`, `space`, `interrupted` or `failed`).
Times are UTC except for the daily wall time.

POST the current revision and all settings as JSON, up to 4 KiB.

```json
{
  "revision": "00000000-0000-0000-0000-000000000001",
  "values": { "enabled": true, "time": "02:30", "keep": 14 }
}
```

Use a 24-hour Vienna time (HH:MM) and an integer from 1 to 90.
Send the same revision and explicit `"values": null` for one immediate backup.
Missing, duplicate and extra fields are invalid. A 202 response contains
`requestId`. Poll GET and match `lastResult.requestId`. The host checks free
space and maintenance again. Errors include 400 invalid settings, 403 role
or origin, 409 busy, low disk space or stale revision, 413 size, 415 content
type and 503 unavailable host or audit. The actions `backup.requested` and
`backup.outcome` carry the signed-in actor. `backup.scheduled` records an
automatic result without a user. There is no restore or download route.

## Partner administrator platform updates

All seven routes require the exact token role `Partner.Admin`. The Next.js proxy
requires same-origin POSTs. Responses use `Cache-Control: no-store`. The API
has no GitHub credentials and cannot start containers. An accepted mutation
queues one bounded JSON request for the host and records the actor and target in
`platform.update.requested`. The API imports the terminal result once under the
same request ID as `platform.update.outcome`, including after database rollback.

| Method | Route | Request |
| --- | --- | --- |
| GET | `/api/v1/admin/updates` | Read the last host status without contacting GitHub |
| POST | `/api/v1/admin/updates/check` | `{}` |
| POST | `/api/v1/admin/updates/schedule` | `{"enabled":true}` or `{"enabled":false}` for daily checks only |
| POST | `/api/v1/admin/updates/prepare` | `{"version":"0.2.0","releaseId":42}` matching the available release |
| POST | `/api/v1/admin/updates/install` | Same fields matching the prepared release, after user confirmation |
| POST | `/api/v1/admin/updates/cancel` | Same fields to discard the prepared release before installation |
| POST | `/api/v1/admin/updates/source` | `{"token":"<GitHub read token>"}`. An empty token removes the stored token and restores anonymous access |

The host tries a new token with GitHub first and keeps the previous one if GitHub
refuses it. The token passes through the API in one private request file, which the
host deletes, and is stored only in the host's restricted environment file. It is never returned,
logged or audited. The request is refused while a release is prepared, during host
maintenance and, except for token removal, until `retryAt`. The repository is read-only here: whoever publishes
in it can run code as root on the host, so only the host administrator can change it.

GET returns 200 with a status such as the following. Treat release notes as
untrusted Markdown text. The archive checksum does not cover them. Newer hosts
limit notes to 16 KiB of UTF-8 and set `release.notesTruncated` when shortened.
The optional `installedRelease` has the same fields as `release`. It holds the
last successfully installed console release for this repository while its version
matches `installedVersion`. Checks do not replace it.

During installation or recovery, optional `fromVersion` identifies the version
before installation, even after the host switches to the new release. During
`preparing`, optional `progress` (for example `{"done":1048576,"total":4194304}`)
counts downloaded archive bytes against the verified asset size. It does not
measure checksum verification or installation. A missing or null field means
no measurement is available. Older hosts and APIs may omit all these fields.

`repository` names the update source. `connected` means the host can use updates,
including anonymous checks and downloads from public repositories. It does not
guarantee access to the repository. The optional `tokenStored` flag reports whether
a token is saved. When absent or null, older helpers require a token and
`connected` also indicates token storage. Only older helpers report `unconfigured`.
A missing or private repository during anonymous access gives cause `repository`,
a rejected token gives `access` and rate limits give `limited`.
The release, step, cause, message, timestamps, request ID and last result can be
null. When there is no version information, `installedVersion` can also be null.

```json
{
  "state": "prepared",
  "installedVersion": "0.1.1",
  "repository": "Rismondo-NET/STYRIMP",
  "connected": true,
  "tokenStored": false,
  "release": { "version": "0.2.0", "releaseId": 42, "notes": "Improved device search." },
  "requestId": "00000000000000000000000000000001",
  "step": null,
  "cause": null,
  "message": null,
  "lastCheck": "2026-12-20T08:54:00Z",
  "automaticChecks": true,
  "nextCheck": null,
  "retryAt": null,
  "lastResult": {
    "id": "00000000000000000000000000000001",
    "action": "prepare", "version": "0.2.0", "state": "prepared",
    "cause": null, "message": null, "rolledBack": false, "at": "2026-12-20T08:55:00Z"
  }
}
```

`automaticChecks` is null until the host supports the schedule. `nextCheck` is
the next daily 03:00 UTC check after any retry delay. It is null while checks
are disabled, unavailable or paused for installation. `lastCheck` is the last
successful check. Enabling checks never downloads or installs a release.

States are `unavailable`, `unconfigured`, `ready`, `checking`, `current`, `available`,
`preparing`, `prepared`, `installing`, `complete`, `failed` and `recovery`. During
installation the host can report `build`, `drain`, `stop`, `backup`, `migrate`,
`trial`, `ready`, `commit`, `start`, `refresh`, `restore` or `restart`. Keep polling
through temporary connection errors while the platform restarts. `cause` is a
short code. Display the API's plain-language `message`. A terminal failure with
`rolledBack: true` means the previous database was restored and readiness passed.

POST accepts JSON up to 4 KiB and returns 202 with `{"requestId":"<32 lowercase hex digits>"}`.
Poll until the matching request is observed. One request may be queued at a time.
Errors include 400 invalid selection or JSON, 401 signed out, 403 role or origin,
409 stale release, busy host or unfinished device work, 413 oversized request,
415 wrong media type, 429 check delayed until `retryAt`, and 503 unavailable
updater, audit or database. No raw provider or host error is exposed.

## Azure usage estimates

[Azure costs sync](AZURE-COSTS.md) is optional and off by default. All responses are
`no-store`. Partner routes require exact `Partner.Admin`. The console checks same-origin mutations.

| Method | Path | Result |
| --- | --- | --- |
| GET | `/api/v1/admin/billing/azure-costs/sync` | `enabled`, `state` (off, never, waiting, running, ok, failed), `lastAttemptAt`, `lastSuccessAt`, `nextAttemptAt`, `problem`, `message`, `stale`, `backgroundJobs`, `failedPeriods`, `months` |
| PUT | `/api/v1/admin/billing/azure-costs/sync` | Send and receive `{ "enabled": true }` or false. Turning sync on queues a run after commit when background jobs are active. Within a minute of the last attempt, the regular worker starts it once that minute has elapsed. Repeating the same setting queues nothing. Disabling preserves snapshots and prevents in-flight publication. |
| POST | `/api/v1/admin/billing/azure-costs/sync/run` | Empty body. 202 queues a sync or acknowledges an already queued request. 409 when off, running, within the one-minute cooldown or background jobs are disabled. |
| GET | `/api/v1/admin/customers/{customerId}/azure/costs` | Partner report for an active customer |
| GET | `/api/v1/customers/{customerId}/azure/costs` | Own active customer with `azure-costs` enabled and `Customer.BillingReader` or `Customer.Admin` |

License billing (`costs`) and Azure billing (`azure-costs`) are independent. Existing customers
start with Azure billing off, including customers with both `azure` and `costs`. The Azure
subscription inventory permission is independent of both reports. Partner reports ignore
the portal switches and include `portalVisible` after applying the customer’s own choices.

`failedPeriods` lists each period whose latest attempt failed, empty otherwise: `period` (`current` or `last`),
`problem` (the code also used at the top), `stage` (`signin`, `connection`, `request`, `operation`, `manifest`,
`download`, `file`, `rows`, `storing` or `unknown`), nullable `reason` (a fixed code such as `manifest-format`, `manifest-storage`,
`file-damaged` or `row-EntitlementId`), a safe `message` and nullable `nextAttemptAt`. `nextAttemptAt` is when the
job continues that period: `retryAt`, but not later than the next daily run at 03:00 UTC (which clears it), and never
before Microsoft's waiting time. Optional additions, all fixed texts or numbers: `category` (`access`, `unavailable`,
`verify`, `local` or `unknown`), `needsAction`, `nextStep` (one step for the administrator), `link`
(`permission-guide`, `app-registrations`, `region-settings` or `failure-guide`; the console maps it to a page or
guide section), `failureCount` (this period, in a row), nullable `failedAt` and
`failedVersion` (time and STYRIMP version of this failure, null when 0.4.19 or older stored it) and `diagnostic` (one line for support: version, period,
stage, fixed code, time of this failure in UTC or `unknown`, failure count; the version only in the form `1.2.3` with
an optional short suffix, otherwise `unknown`). The same fixed codes appear in the log and the failure event.
A refused download address has a code for its kind, such as `manifest-storage-national` or `manifest-storage-lookalike`.
Provider answers, addresses and identifiers never do, and never appear in `diagnostic`.
`backgroundJobs` is false while the background jobs of this installation are off. Nothing is retried then.
While a request is queued, `nextAttemptAt` is its time. During a run it can be a recovery
deadline. The sync response also supports these optional progress fields for partner administrators.

- `readAt` is the server time. `earliestCheckAt` is the earliest known future check in UTC,
  null if already due, unknown or disabled. A worker can start later. Do not display elapsed
  times as upcoming checks, including the times in `failedPeriods`.
- `waitingForInvoices` is true when a saved Microsoft invoice operation blocks due usage.
- `periods` is empty while disabled. Otherwise each entry has `period` (`current` or `last`),
  `month` (YYYY-MM in UTC), `state` (`waiting`, `preparing`, `available`, `kept`, `empty` or
  `failed`), nullable `startedAt` for an outstanding export and `hasSnapshot` for that month.
  An outstanding operation is the last saved progress. It does not establish a percentage
  or distinguish a provider wait from a download or import. Failure details stay in `failedPeriods`.
  A retry accepted by Microsoft shows as `preparing` while the earlier failure remains
  in `failedPeriods` until publication. On the first day of a UTC month, a retry of the
  previous run can finish after midnight. Until the first daily reset at 03:00 UTC,
  only a snapshot published since midnight confirms a refresh for that month.
  These fields describe the partner account. A particular customer's report can still be empty.
A success with no `months` means that Microsoft reported no usage. It does not show that there is none.

Sync months contain `month`, `dataThrough`, `syncedAt`, `lineCount`, `unmatchedCustomers`
(distinct count) and `keptEarlierData`. Times are nullable UTC timestamps. Only administrators
see problem codes and safe messages. Switch changes, manual requests, the first failure
and recovery appear in Activity.

Every minute a worker checks for due work. It requests current and previous unbilled
usage from Graph at 03:00 UTC, resumes pending operations for up to six hours and backs off
after failures. Each period publishes atomically after validation of all gzip JSON Lines
parts (128 parts, 96 MB each, 512 MB compressed total, 256 MB expanded per part, 256 KB per
line and 750,000 records per period). The charge start identifies the billing month.
An empty period counts as answered. It cannot erase a month. Earlier cutoffs and fewer
lines for the previous period retain existing data. Last success requires both periods
to answer. Live behaviour has not been verified.

Both reports accept optional `?month=yyyy-MM`, defaulting to the latest available month
for this customer. Optional `subscriptionId` (GUID) filters totals, previous month, days
and services. The response includes the selected `subscriptionId` and keeps the full
subscription list for the month. Only the matching line belongs in the filtered breakdown
and CSV. An unknown subscription, one outside this customer or one without usage that
month returns the same 404. Both reports return `month`, `months` (descending), `currency`, `billed` (always
false for these provisional snapshots), `dataThrough` (ISO date), `lastSyncedAt`, `stale`,
`total`, `previousTotal`, `days`, `subscriptions` and `services`. Stale means the earlier
snapshot was kept or no complete sync succeeded in the last 48 hours. Breakdown entries
contain `name`, `id` (subscription GUID or null) and `total`. Only partner reports add
`cost` to each item and `cost`, `markupPercent` and `previousCost` to the report. With no
usage the arrays are empty and the month is null. A missing selected month returns 404.
Previous totals compare the same elapsed days, or null without an adjacent month in the
same currency.

Amounts are provisional estimates before tax. Reservations and savings plan purchases
are excluded. Costs include negative credits and are summed before storage at 12 decimal
places. Both months use the first configured markup in this order — customer Azure,
partner Azure, customer license, partner license. Without a markup, prices are null. Round to cents with midpoint ties away from zero. Each
breakdown line is the difference between consecutive rounded cumulative amounts in display
order, so each breakdown adds up to the displayed total.

Both reports support an optional `forecast` for the current unbilled UTC month.
It follows `subscriptionId` when supplied. Subscription rows in scope also have
`forecast` when the report has an amount. An absent or null object means no forecast
applies. All amounts use the snapshot currency and the report's current pricing.

| Forecast field | Meaning |
| --- | --- |
| `total` | Nullable customer price. Only partner reports can also include `cost` (Microsoft cost). |
| `reason` | Null with an amount. Otherwise gives the reason the forecast is unavailable. |
| `from`, `through` | Inclusive ISO dates in UTC, nullable. First usage in the sample (earliest across subscriptions) and the date three days before publication. |
| `monthDays` | Number of days in the billing month (28–31). |
| `missingDays` | Calendar days without rows from first usage through the cutoff, summed separately for each subscription. These count as zero in the average. |
| `withoutProjection` | Number of subscriptions with fewer than seven calendar days from first usage through the cutoff, including those with no sample rows. Their recorded totals are included without extrapolation. |

Reasons are `tooEarly` (before the update on the 10th), `unpriced` (customer only),
`stale` (retained snapshot or snapshot over 48 hours old), `off` and `failed` (current
period awaiting recovery). Customers receive `stale` for `off` and `failed`.
The report's existing `stale` flag still tracks success across both periods.
A failed previous period alone does not prevent a current forecast.

Within each subscription, a service with positive daily totals on two or more
sample days counts as recurring. Divide these positive totals by the calendar
days from first usage in the month through the cutoff. Multiply by the days left
in the month after the cutoff, then subtract positive amounts already reported
for the same service after the cutoff in that month. Do this for each service and
add only positive remainders to the full amount so far. This counts net credits and single-day
purchases once. Combine subscriptions before rounding. Each displayed forecast
is at least its corresponding amount so far, including any allocated cent.
See [forecast limits](AZURE-COSTS.md#month-end-forecast).

## License quotations

For one customer use `/api/v1/admin/customers/{customerId}/quotations` (exact
`Partner.Admin`) or `/api/v1/customers/{customerId}/quotations` (own active
organisation, `prices` enabled, Viewer, LicenseManager or Admin). Only the
customer route takes answers. It also requires `licenses`, LicenseManager or
Admin and a mode that allows license requests. Responses use `no-store`.

| Method and suffix | Audience | Behaviour |
| --- | --- | --- |
| GET | Both | Newest number and version first. Optional `search` (number or product, up to 100 characters), `state` (all, draft, sent, accepted, declined, withdrawn, superseded or expired), `requests` (all, created or none) and `cursor`. Returns `{ items, counts, total, nextCursor }`, up to 50 at a time. Counts apply the search and request filter before the state selection. Missing counts mean zero. Staff get 403 for a suspended customer. |
| GET `/{id}/pdf` | Both | Download the frozen version with number, version, validity and totals by billing period excluding VAT. |
| POST | Staff | Same input and 128 KiB limit as the estimate PDF below. Save a draft at current selling prices. An unavailable price rejects the whole quotation and identifies the product and SKU. |
| POST `/{id}/edit` | Staff | Include `estimate` with the same input. Reprice the draft in today's billing currency and recalculate validity from today. |
| POST `/{id}/send` | Staff | Publish a valid draft to the portal when prices are enabled. Supersede a still-sent version, even if expired. An existing acceptance blocks sending. |
| POST `/{id}/revise` | Staff | Start a new draft for the latest sent, declined or withdrawn version using current prices and 14 days of validity. The prior version stays visible. |
| POST `/{id}/accept` or `/{id}/decline` | Customer | Optional `note` up to 500 characters without control characters except line breaks and tabs. Change an answer until expiry, withdrawal, conversion or publication of a newer version. |
| POST `/{id}/withdraw` | Staff | Withdraw a sent or accepted version before conversion. |
| POST `/{id}/delete` | Staff | Require `confirm: true`. Delete one unconverted version, including a draft. Deletion never reopens an earlier answer. |
| POST `/{id}/convert` | Staff | Create one local license request per line on an accepted, unexpired version without a newer draft. Check the offers and request mode first. A failure rolls back every request, its activity and the conversion. |

Every POST to an existing version requires its last `updatedAt` in the JSON
body. A stale change, repeated conversion or incompatible state returns 409.
A missing or invisible version returns 404. Request mode `view_only` refuses
conversion with 403. In `self_service` the local requests start approved,
in `approval_required` they await approval. Each confirmation note contains
only the quotation number, version and line number. No price is copied to
a request. No order, provider write or email results from this workflow.

POST returns the affected version, except deletion which returns `{ id }`.
The version fields are `id`, `number`, `version`, `label`, `status`, `expired`,
`replaced` (a declined version followed by another publication), `currency`,
`priceListMonth`, `validUntil`, `note`, `answerNote`, `createdAt`, `sentAt`,
`answeredAt`, `convertedAt`, `updatedAt`, `items` and `totals`. Each line has
the estimate `item`, `name`, `unitPrice`, `total` and nullable `requestId`
(staff only, null for customers). Totals have `billingCycle` and `amount`.
Amounts are decimal strings in the quotation currency. Validity includes
the whole final Vienna day. Expiry is derived and leaves the stored status
intact. The expired filter groups expired sent, accepted and declined
versions before conversion. The portal excludes drafts from all results,
including counts, downloads and Activity. The Billing area of customer
Activity includes only published events for visible versions. The target
shows the quotation number and version while that version exists.

## Billing estimates

All routes require authentication. All partner
routes, including the impact preview, require exactly `Partner.Admin`. The console checks
same-origin requests. Error bodies have a plain `message`. Settings changes
and imports include an audit event. Amounts are decimal, excl. VAT.
On both markup writes, omitting `azureMarkupPercent` preserves its stored value. Explicit
null clears it and zero means no markup. Both accept an optional `original` with the values
the sender started from: `markupPercent` and `azureMarkupPercent`, and for a customer also
`market`. If the stored values differ, nothing is saved and the answer is 409. License estimates, PDFs and store prices use only
the license rate.

| Method | Under `/api/v1/admin/billing` | Contract |
| --- | --- | --- |
| GET | `/settings` | `market`, `currency`, nullable `markupPercent` and `azureMarkupPercent`, `countries` (ISO code to English name) and current `month` |
| POST | `/markup` | Required `markupPercent`, null to unset, otherwise 0 through 1000 with at most two decimal places. Optional `azureMarkupPercent` follows the same rules. Returns both saved values |
| POST | `/region/impact` | Given default `market`, partner billing `currency`, returns counts `customers`, `products` for affected customers and the union of distinct priced product/SKU pairs in their old and new monthly lists |
| POST | `/region` | Same input plus both reviewed counts. Returns counts, or 409 if the impact changed |
| GET | `/customers` | Array of `id`, `name`, nullable overrides `market`, `markupPercent`, `azureMarkupPercent`, resolved `effectiveMarket`, `effectiveCurrency` (partner billing currency), `effectiveMarkup`, `effectiveAzureMarkup`, `enabled` (license billing), `azureEnabled` (Azure billing), `showPrices` (prices entitlement) and `licensesCommerceMode` |
| POST | `/customers/{customerId}` | `market` and `markupPercent` required. Optional `azureMarkupPercent` follows the same markup rules. Each null independently restores inheritance. Optional `enabled` changes only license billing, `azureEnabled` only Azure billing, optional `showPrices` only the prices entitlement. Returns the submitted values |
| POST | `/uploads?market=AT&month=2026-12` | Raw binary CSV or ZIP body and percent-encoded `X-File-Name` header. See [upload limits and columns](PRICE-LISTS.md). Returns 202 with `id`, or 200 when job hosting is off and the import ran inline. Poll lists for publication or failure |
| GET | `/lists` | `asOf`, UTC `month`, `countries` (market, latest non-future active list, available and needed currencies, current-month flag), last 50 `uploads` with id, market, month, fileName, sha256, uploadedBy, uploadedAt, rowCount, active, status (pending/completed/failed), userErrorReason, automatic and lastCheckedAt. A failed list never replaces the active one. Manual imports with fewer than half the rows or any lost currency for the same market and month remain completed and inactive with a warning in `userErrorReason` |
| GET | `/lists/{id}/review` | For a completed inactive list, return `activeId`, `activeFile`, `activeRows` and nullable `warning` compared with the current list for that market and month |
| GET | `/lists/{id}/changes` | Read-only offer comparison for partner administrators. Optional `against` (upload GUID), `kind` (added, removed, repriced, ambiguous), `search` and one-based `page`. See below |
| POST | `/lists/{id}/activate` | Confirm a held list or restore a previous completed list with the reviewed `activeId`. Returns `id`. The switch and audit are atomic. Missing candidate returns 404, ineligible candidate, mismatched market or month, or a changed active list returns 409 |
| GET | `/recurring-sales` | Current list estimates for active customers with licenses, grouped by currency and billing cycle. Read-only with `Cache-Control: no-store`. See below |
| GET | `/customers/{customerId}/estimate` | As below with each subscription wrapped under `subscription`, plus nullable `daysToRenewal` (auto-renew only, Vienna dates) and `pricing` (unit cost, markupPercent, sellingPrice, erpPrice, total and aboveErp) |
| GET | `/customers/{customerId}/requests/{requestId}/estimate` | Exact Partner.Admin. Read today's estimate for a license purchase or seat change of an active customer. Returns 404 for another customer's request or an unsupported action |
| GET | `/customers/{customerId}/estimate-options` | Required positive integer `quantity`, optional `search` (up to 100 characters, literal name or product/SKU match). Returns `currency`, `more` and up to 50 priced `options` with `name`, `unitPrice` and an `item` ready for the PDF request. Refine the search when `more` is true |
| POST | `/customers/{customerId}/estimate-pdf` | Download a non-binding estimate as an `application/pdf` attachment with `Cache-Control: no-store`. See below |

**Recurring sales.** The response contains `asOf`, `customers`, `totals`, `unpriced`,
`incomplete` and `notIncluded`. One snapshot covers stored active license subscriptions,
the current UTC month's active lists and the same pricing rules as the
individual estimate. No sync runs. The billing visibility switches do
not limit this administrator report. It excludes Azure usage, VAT and actual invoices.

Each customer has `id`, `name`, `markupMissing` (after inheritance), nullable
`subscriptionsReadAt` and `lastSyncStatus`, `inventoryStale`, `unpriced`,
`incomplete` and `totals`. The time since the last successful read is the
difference between `asOf` and `subscriptionsReadAt`. A missing read, a failed
latest sync or a read older than 48 hours or in the future sets
`inventoryStale`. An active customer without the `licenses` module is listed
only while stored active subscriptions remain. `notIncluded` counts active
customers left out for this reason whose licenses were never read, so their
sales may be missing. The customer
is incomplete if the inventory is stale or any stored subscription lacks a
selling price. The whole report is incomplete if any customer is incomplete.
An empty totals array means no active licenses in storage. Check the read
time before interpreting an empty array.

Both `totals` arrays group by `currency` and `billingCycle` without conversion.
Each group has `subscriptions` and `unpriced` counts. Unpriced subscriptions
include those without a markup or a matching list price. Only lines with
both prices contribute to `sellingPrice`, `partnerCost` and `margin` (selling
price less partner cost). These values are null without a priced line.
`marginPercent` is 100 times the group's margin divided by its selling price,
rounded to two decimal places, or null for zero or unknown sales.
`costWithoutSellingPrice` separately sums known costs on excluded lines,
or is null when none are known.

**Request estimates.** The response contains `isEstimate: true`, `currency` and
nullable `listMonth`, `billingCycle`, `seats`, `total` (selling price) and
`partnerCost`. Both amounts exclude VAT and cover one billing period. A
purchase needs an unambiguous product, SKU, term and billing plan. For an
existing subscription, the requested total selects the tier. Only seats
above the current synced count contribute. For a relative change the target
comes from the request's recorded expected total. An unknown target, an
unmatched offer, a reduction or a renewal has no monetary estimate. Zero
`seats` means no additional seats are needed. A missing markup leaves
`total` null. The response uses `Cache-Control: no-store`. Requests,
notifications, audit events and webhooks receive no estimate.

**Price estimate PDFs.** Send a JSON body up to 128 KiB with `items` (1–50),
`validDays` (1–30, defaults to 14) optional `note` (up to 500 characters) and optional `currency`.
A `currency` that differs from the current billing currency returns 409.
Each item requires `productId`, `skuId`, `termDuration`, `billingPlan` (nonblank
strings up to 100 characters each) and a positive integer `quantity`.

Both operations use the customer's effective billing country, partner billing
currency and current UTC-month list. They require an active customer (404 if
unknown, 409 if suspended, 400 for a missing billing country). Customer portal
visibility switches do not restrict the partner administrator. Each line uses
the commercial store price for its quantity and term. An unavailable price
rejects the entire PDF with 400 and identifies the product and SKU.

The creation date is the Vienna calendar date. Validity ends on that date plus
`validDays` calendar days. Totals exclude VAT and are separate per billing cycle.
The PDF is neither an offer nor an invoice. Microsoft's prices at order time
apply. Generation stores no document, note or request. The
`billing.estimate.generated` audit event records the customer, line count,
valid-until date, currency and totals by cycle. A new
download calculates prices again.

For **offer changes**, an inactive upload defaults to the active list for its
country and month. An active upload defaults to the latest earlier active month
in the same country. Without a default baseline the response is
`{ "comparable": false }`. An explicit `against` can select an inactive upload.
Unknown IDs return 404. Identical IDs, incomplete lists or different countries
return 409. Invalid filters or page numbers return 400. Two comparisons run at a time.
A request that waits longer than 30 seconds returns 503.

A successful comparison returns `comparable: true`, `against`, `oldDate` and
`newDate` (ISO dates), unfiltered `totals` keyed by kind, filtered `total`,
`page`, `pageSize` (50) and `items`. Search matches a literal substring of a
product or SKU ID or effective catalogue title on either side, ignoring case.
Results sort by the fields of `offer` in order, ascending with nulls last.
An out-of-range page has an empty array. Each item contains

- `offer` with `productId`, `skuId`, `termDuration`, `billingPlan`, `segment`,
  `currency`, nullable `tierMin` and `tierMax`
- `productTitle`, `skuTitle` (IDs if unavailable) and `kind`
- nullable whole-term `oldCost`, `newCost`, `oldErp`, `newErp`, `difference`
  (new cost minus old) and `percent` (100 × difference / old cost, null
  when either cost is unavailable or the old cost is zero).

See [reference dates and conflicts](PRICE-LISTS.md#compare-offers).
These fields are exclusive to the partner administrator endpoint.

Customer endpoints under `/api/v1/customers/{customerId}/billing` require
customer scope. `GET /estimate` needs module `costs` and the role
`Customer.BillingReader` or `Customer.Admin`; `GET /prices` and
`GET /price` need module `prices`, so prices in the license store can be
turned off without closing the Billing page. A disabled module or another customer’s
ID returns 403. Only active non-Azure license subscriptions are included.

- `GET /estimate` returns `isEstimate: true`, `asOf`, nullable `listMonth`,
  `subscriptions` (id, name, quantity, billingCycle, termEnd, noEndDate, autoRenew,
  unitPrice, total, currency), and `totals` (currency, billingCycle, amount).
  Both customer and partner estimates include nullable `subscriptionsReadAt`
  (last successful inventory read) and `lastSyncStatus` for the latest attempt.
  `asOf` is the estimate calculation time. A failed read can leave an older
  inventory available. A null read time means no recorded successful read.
- `GET /prices?product=FICT-1:0001&product=FICT-1:1:P3Y:Annual` takes 1 to 100
  `product:sku` or `product:sku:term:plan` values in any combination. The shorter
  form defaults to P1Y and Monthly. Optionally supply one positive integer
  `quantity` per product in the same order, for example
  `?product=FICT-1:1&quantity=2&product=FICT-1:1&quantity=12`.
  Omit all quantities for one seat each. Invalid or mismatched quantities
  return 400. Returns `isEstimate: true`, `currency`, nullable `listMonth`
  and `items` (`product` as sent, `quantity` and nullable `unitPrice` per
  license per billing period for that tier). Identical pairs appear once.
  Only current-month prices are eligible.
- `POST /seat-prices` is a read for the license cart. Customers need both
  `prices` and `licenses`. Staff need exact Partner.Admin. Send a JSON array
  of 1–100 items (32 KiB maximum), each with `subscriptionId` (local GUID),
  `currentQuantity` (positive integer) and `quantity` (higher resulting total).
  Invalid input returns 400. Returns `isEstimate: true`, `currency`, nullable
  `listMonth` and `items` in input order with `subscriptionId`, `quantity`,
  nullable `billingCycle` and nullable selling `unitPrice`. An unknown or
  foreign subscription, a changed current count or an unavailable price
  leaves the amount null. Multiply by `quantity - currentQuantity` only.
  No partner figures are returned. The response uses `Cache-Control: no-store`.
- `GET /price?productId=FICT-1&skuId=0001&termDuration=P1Y&billingPlan=Monthly&segment=Commercial&quantity=1`
  requires product and SKU. Optional fields default to the values shown.
  Returns `isEstimate: true`, nullable `unitPrice`, `currency`, `billingCycle`
  and nullable `listMonth`. No provider lookups, fees or orders.

A null price means “Price on request”. Omit those lines from totals. The
current list gives an estimate because a running term retains its original
price. Dates for price validity and list months are calendar dates. Event
timestamps are UTC. Both estimates use the same `termEnd` and `noEndDate`
rules as the license lists. Neither estimate includes cancellation deadlines.

## Integration reads

Use HTTPS and `Authorization: Bearer <credential>` with a credential from
**Settings > API access**. Browser sessions and Entra tokens cannot authorize
integration or console certificate calls. API credentials cannot sign in to
the console, make purchases, submit requests, change devices or edit settings.
Their only possible write is the separately granted console certificate replacement.

The following routes accept **GET** under `/api/v1/integration`. Each list returns
`items` and `nextCursor` (null at the end). Pass `limit` (1–200, default 50) and
the previous `nextCursor` as `cursor` on the same list. Rows are ordered by local
UUID. Only lists accept query parameters. Timestamps are ISO 8601 UTC.

`requests` and `activity` also accept `since`, a UTC time ending in `Z` such as
`2027-01-31T08:00:00Z`. They then return only requests updated or activity recorded
at or after it. Keep the same `since` on every page. To follow changes, keep
the `Date` header of the first page's response, which is the time of the server and not of
your computer. On the next round pass that time minus five minutes. A change can be saved
shortly after its recorded time, so expect an `id` again and compare it with what you have.
Read the lists once a day without `since`. A request you know that is missing from the
complete list was deleted.
A request for the next renewal has a `renewalDate` and the open statuses `renewal_pending` and
`renewal_approved`. New statuses can be added, so treat an unknown one as open.

| Path | Permission | Response or list item fields |
| --- | --- | --- |
| Root | Any integration read | `name`, `expiresAt` (null for no expiry), `actions`, `customerIds` |
| `/customers` | `customers:read` or any other customer read | `id`, `name`, `status`, `modules` |
| `/customers/{customerId}/devices` | `devices:read` | `id` (Partner Center device ID), `serialNumber`, `manufacturer`, `model`, `productKeyPresent`, `hardwareHashPresent`, `deviceGroupId`, `deviceGroupName`, `uploadedBy`, `uploadedDate`, `policyId`, `profileId`, `snapshotSyncedAt` |
| `/customers/{customerId}/subscriptions` | `subscriptions:read` | `id`, `partnerCenterSubscriptionId`, `friendlyName`, `skuId`, `skuPartNumber`, `quantity`, `status`, `isAzurePlan`, `termDuration`, `billingCycle`, `autoRenewEnabled`, `commitmentEndAt`, `lastSeenAt` |
| `/customers/{customerId}/requests` | `requests:read` | `id`, `actionType`, `status`, `renewalDate`, `requestedQuantity`, `requestedSeatDelta`, `targetSkuId`, `partnerCenterSubscriptionId`, `targetAzureSubscriptionName`, `createdAt`, `updatedAt` |
| `/customers/{customerId}/billing-estimate` | `billing:read` | Subscription `id`, `billingCycle`, estimated selling `unitPrice` and `total` (null if unavailable), `currency` |
| `/customers/{customerId}/activity` | `activity:read` | `id`, `createdAt`, `area`, `message` from the safe activity catalogue, `result`. Entries for partner administrators only, such as changed customer tags, are left out, as in webhooks |
| `/platform` | `platform:read` | `installedVersion` and `availableVersion` (null when unknown), independent of customer scope |

`commitmentEndAt` is the end as Microsoft sent it, in UTC. Year 9999 means no end date and null means unknown. Read its UTC date as the last day of the term.

Use the local customer UUID returned by `/customers`. Partner credentials read
the granted data even when the corresponding customer portal module is off.
`customerIds` is null for all current and future customers, an array of selected
IDs for a restricted credential, or empty on the integration root when no
customer permission was granted. Deleted IDs grant nothing. Suspended customers
appear in the list with their status. Customer data routes return 409 for them.
Unknown and out-of-scope customers return the same 404.

These reads use local data, including the saved device inventory and subscription
snapshot. They never call Partner Center or start a sync or update check.
Responses omit registration secrets, provider payloads, staff notes, audit details,
purchase costs and markups. Reads update last use without adding an audit event.

```sh
curl --fail --silent --show-error -H "Authorization: Bearer $STYRIMP_API_TOKEN" \
  "$STYRIMP_URL/api/v1/integration/customers?limit=50"
```

Invalid query parameters return 400, invalid, expired or revoked credentials
return 401 and missing permissions return 403. The API allows 120 successful
requests per credential per UTC minute across both machine route groups, counted
in memory. This and the separate failed sign-in limits return 429 with
`Retry-After`. Responses use `Cache-Control: no-store`.

## Console certificate

Use HTTPS and the same bearer authentication for these three routes. Certificate
permissions apply to the installation. Credentials issued before integration reads
retain exactly their certificate permissions. Use the STYRIMP prefix `/api/v1`
for the FLYTIMP console certificate contract.

| Method and path | Required action | Response |
| --- | --- | --- |
| `GET /api/v1/platform-certificate` | `platform-certificate:read` | Listener status |
| `POST /api/v1/platform-certificate/deployments` | `platform-certificate:write` | Deployment, HTTP 202 while installing or 200 for a terminal record |
| `GET /api/v1/platform-certificate/deployments/{deploymentId}` | `platform-certificate:read` | Deployment, HTTP 200 |

Status contains a stable installation UUID in `instanceId`, `platformVersion`,
`hostname`, `externalHostname` and `customerHostname` (empty when not configured),
numeric `port`, `customerCertificate` (the additional listener certificate or
null, also available in the administrator certificate settings),
`customerCertificateCode` (null, or why the customer listener could not be
verified, for example `HOSTNAME_MISMATCH`. The console certificate is still returned),
`certificate`, the latest `deployment` or null and `credential` with
`expiresAt` (null when the credential does not expire) and an array of the granted `actions`. The UUID survives updates and
restores on the same host. An installation rebuilt on a new host gets a new one. A fresh
connection to Caddy supplies the leaf. Its public fields are `fingerprint`,
`notBefore`, `notAfter`, `dnsNames` and `chain` (leaf-first PEM string without
the root, except for a self-signed leaf). Times are UTC. Both fingerprints in a
request are SHA-256 over DER leaf bytes, written as 64 lowercase hex digits.

POST exactly these five JSON fields with Content-Type application/json.

| Field | Value |
| --- | --- |
| `deploymentId` | A new caller-generated UUID, reused for retries |
| `expectedFingerprint` | Fingerprint read from the current listener |
| `fingerprint` | Fingerprint of the replacement leaf |
| `pfx` | Standard base64, at most 1 MiB decoded, one private key and its ordered chain |
| `password` | PFX password, up to 4,000 characters, possibly empty |

Include all console DNS names, including any external and customer names. Use
RSA of at least 2048 bits or P-256/P-384. The certificate must permit Server
Authentication and Digital Signature and be valid now and for more than one day.
Include issuing certificates. A lone leaf is accepted only if self-signed or
directly issued by an already trusted root. Use SHA-256 or stronger with a
self-signed certificate. Do not send query parameters, cookies or extra fields.

A deployment contains `deploymentId`, `state`, `code`, `fingerprint`,
`previousFingerprint` and `updatedAt`. The ID and both fingerprints identify
a retry, including when a client re-exports the PFX. The existing result wins.
If the requested leaf is already active, the result is installed without a write.
Only one installation runs at a time. The 20 latest completed results remain
available. After a lost response, read the ID or retry the original request.

| State | Meaning |
| --- | --- |
| `installing` | Poll the deployment. The API also records the outcome automatically. |
| `installed` | The new certificate was confirmed. The code is empty. |
| `restored` | The old certificate was confirmed after a failure. Check the code and use a new ID. |
| `failed` | The previous certificate could not be confirmed. Check the listener and host service before retrying. |

Terminal failure codes are `WRITE_FAILED`, `LISTENER_CHECK_FAILED`, `INTERRUPTED`
or `RESTORE_FAILED`. Refusals include a safe `error` string. Authentication
failures return 401, missing permission returns 403 and repeated failed attempts
return 429 with Retry-After. The web server limits failed attempts per Caddy
peer and overall. The API also limits failures from its immediate peer and overall.

| HTTP status | Refusal code and next step |
| --- | --- |
| 400, 413, 415 | Check the UUID, JSON body, PFX size and content type. |
| 404 | `DEPLOYMENT_NOT_FOUND` — check the ID and retention window. Restoring an older database also removes later records. |
| 409 | `DEPLOYMENT_CONFLICT` — the ID already identifies different fingerprints. |
| 409 | `DEPLOYMENT_RUNNING` or `PLATFORM_BUSY` — wait for deployment or maintenance to finish. |
| 409 | `CERTIFICATE_CHANGED` — read the listener again and check for a change on disk. |
| 409 | `HOSTNAME_NOT_SET` or `HTTPS_NOT_MANAGED` — check the host settings and service. |
| 422 | `CERTIFICATE_INVALID`, `FINGERPRINT_MISMATCH` or `HOSTNAME_MISMATCH` — correct the material or names. |
| 503 | `LISTENER_CHECK_FAILED` — check Caddy and retry the read. |

### Console uploads

The browser uses the regular Entra session and exact `Partner.Admin` role.
The Next.js proxy checks the origin and uses `Cache-Control: no-store`.
Both upload POSTs accept JSON up to 1,450,000 bytes. Use either `pfx` (standard
base64, up to 1 MiB decoded) and `password` (up to 4,000 characters, possibly
empty), or `chain` (leaf-first PEM text up to 1 MiB) and `key` (one matching
unencrypted PEM private key up to 32 KiB). The DNS, validity, usage and chain
checks above apply to both formats.

1. `POST /api/v1/admin/certificate/preview` accepts only the files and password
   as applicable. It checks the material in memory and reads the listener.
   It returns `certificate` with `dnsNames`, `issuer`, `notAfter` and `fingerprint`,
   plus `expectedFingerprint` and a new `deploymentId`. Nothing is installed,
   queued or stored.
2. After confirmation, `POST /api/v1/admin/certificate/deployments` sends the
   same files with `deploymentId`, `expectedFingerprint` and `fingerprint` at
   the top level. It repeats validation and uses the deployment contract,
   HTTP statuses and refusal codes above. Read the latest deployment with
   `GET /api/v1/admin/certificate`. A changed listener or file requires a new
   check unless the requested leaf is already active. The signed-in user is
   the actor for the request, any refusal and the outcome.

### Internal certificate

Only the console can `POST /api/v1/admin/certificate/internal`. The exact
`Partner.Admin` role and same-origin check apply. Send just `deploymentId`
(a fresh UUID), `expectedFingerprint` (the served leaf) and `confirm: true`
as JSON up to 4 KiB. No certificate, key or replacement digest is accepted.
A stale or already internal listener returns 409. Deployment states, retries,
refusals and actor auditing follow the upload contract. The fingerprint is
empty until the host confirms the issued leaf against the internal authority.
The console GET also returns `internalDeployment`, which identifies the latest
request even when automatic renewal has since changed the leaf. The machine
credential has no internal switch action. Its three endpoints are unchanged.

### Credential management

The normal Entra-authenticated partner API requires the exact `Partner.Admin` role.
Browser changes must come from the console origin.

- `GET /api/v1/admin/certificate` returns the public `certificate`, `issuer`,
  `deployment`, `credentials` and a safe `message` when the listener is unavailable.
  `automatic` is true for the internal certificate, which Caddy renews itself.
- `GET /api/v1/admin/certificate/credentials` returns the metadata array, newest first.
- `POST /api/v1/admin/certificate/credentials` accepts `name` (1–100 characters),
  certificate flags `canRead` and `canWrite`, optional `actions` (the seven integration
  reads above), `customerIds` and an optional future `expiresAt`. Without an expiry the
  credential remains valid until revoked. Choose at least one permission. Omit
  `customerIds` or send null for all current and future customers. A selection requires
  a customer permission and a nonempty array of existing customer UUIDs. Unknown
  actions and invalid selections return 400. To change permissions or scope,
  create a new credential and revoke the old one.
  The response has `credential` and a one-time `token`. Credentials with either
  certificate permission use `stycert_`, all others use `styapi_`. Each prefix
  precedes a lowercase UUID, a dot and 43 base64url characters.
- `DELETE /api/v1/admin/certificate/credentials/{id}` revokes the credential
  immediately for new requests and returns its updated metadata.
- `DELETE /api/v1/admin/certificate/credentials/{id}/record` deletes a revoked or
  expired credential and returns `id` and `deleted`. 409 `CREDENTIAL_ACTIVE` asks to revoke it
  first, 409 `DEPLOYMENT_RUNNING` to wait for its deployment.

Credential metadata includes the request fields, `id`, `createdAt`, `revokedAt`
and `lastUsedAt`. Only the digest of the 256-bit bearer is stored. Audit actions
are `certificate.credential.created` (including actions and customer scope), `certificate.credential.revoked`,
`certificate.credential.deleted` (with the name),
`certificate.requested`, `certificate.refused` and `certificate.outcome`.
Machine deployment details identify the credential by UUID. Console uploads have no credential ID. The audit never contains
the token, PFX, password or key.

## Software deployment

All responses use `Cache-Control: no-store`. Only exact `Partner.Admin` can list or test connections.
`GET /api/v1/admin/flytimp` returns an array of all customers, including suspended customers,
without contacting FLYTIMP or starting a refresh. Each row has `customerId`, `name`, `tenantId`,
`status`, `linked`, `baseUrl`, `flytimpCustomerName`, `credentialExpiresAt`, `showToCustomer`,
`summaryAt`, `lastAttemptAt`, `userErrorReason`, `state`, `ready` and `readyReason`.
Unlinked customers have null connection details and visibility off.
The list and partner status may also include `portalVisible`. This indicates whether the report
is available to signed-in customer users. It requires `showToCustomer`, active customer status
and no installation or customer access hold. Software has no separate portal module switch.
A failed refresh does not withdraw access to a saved report.

`GET /api/v1/admin/flytimp/page` uses the same permissions and stored data. It returns up to 50
`items` (same fields plus `id` equal to `customerId`), `total`, `counts`, `nextCursor`, the ten most
frequent `addresses` and `linked` (the row for optional `customerId`, independent of filters, or null).
`search` matches name, tenant ID, address or FLYTIMP customer name literally, ignoring case (256 characters maximum).
`counts` includes the matching total under the empty key and counts by state before applying `view`
(one state or empty for all). Use `sort` (customer, state, workspace, address, expiry, report or visible),
`direction` (asc or desc) and `cursor` for subsequent pages. Invalid marks, unknown, repeated or invalid
parameters return 400.

The list and partner status share the same readiness rules. A successful report is required.
A rejected or unreadable credential, a customer mismatch or an expiry date before today in
Vienna blocks enabling visibility. The state is `not_configured` without a link,
`needs_attention` for these definite failures, `unavailable` for a temporary read failure or
missing report, and `ready` otherwise. A temporary outage with a saved report still has
`ready:true`. When false, `readyReason` explains what to do. Read failures never hide a report.

Per-customer partner routes start at
`/api/v1/admin/customers/{customerId}/flytimp`. Partner administrators and partner
device operators can read and refresh. Only exact `Partner.Admin` can change the connection.
The console checks the origin of writes.

- `GET` includes `state`, `ready` and `readyReason`. Overview passes `?storedOnly=true` to read the saved summary without starting a refresh. When unlinked, `linked:false` and
  `baseUrl` give the most recently linked address or null.
  A linked response has `linked:true`, `baseUrl`, `flytimpCustomerName`, `credentialExpiresAt`,
  `showToCustomer`, `lastAttemptAt`, `userErrorReason` and the software status below.
- `POST /test` takes `{baseUrl, credential}` and runs the same checks as saving, including
  read reservations and throttling. It returns `{flytimpCustomerId, flytimpCustomerName, tenantId}`
  without saving the credential, link or report.
- `PUT` takes `{baseUrl, credential, credentialExpiresAt, flytimpCustomerId}`. Use an HTTPS origin and a new
  bearer credential scoped to one customer with only `reporting:read` and `update-health:read`.
  The expiry is an optional calendar date. STYRIMP reads the scoped customer list and requires
  exactly one entry with the matching directory, then reads reporting and update health again
  before saving. STYRIMP cannot inspect permissions or distinguish a selector that currently
  returns one customer. Existing links with broader lists can still refresh if the saved
  customer remains the only match. The optional `flytimpCustomerId` confirms the tested match.
  A different match returns 409 without saving. Changing origin or FLYTIMP customer turns
  visibility off and records that change in Activity. Rotating a credential alone keeps visibility.
  An invalid connection returns 400 and leaves the previous link unchanged. New links start hidden.
- `PUT /visibility` takes `{showToCustomer:true|false}`. Enabling before readiness returns 409.
  A linked customer can always be hidden. `DELETE` removes the link, report and
  encrypted credential. Revoke the credential in FLYTIMP too. These changes and linking return
  `{message}` and record partner-only Activity with the address and customer name.
- `POST /refresh` waits for a read and returns the current linked response. A failed read
  keeps the last successful summary and its time. Rate limits defer retries. It returns 409
  while the connection is being replaced and 503 when the result could not be saved.
- `GET /api/v1/customers/{customerId}/software` requires customer scope and no module.
  It returns 404 unless linked and visible. It returns only `summary`, `summaryAt` (last successful
  read), `unavailable` (last read failed) and `refreshing`. No connection settings are exposed.

Opening partner status or visible portal software starts a background read if the last attempt was over 15 minutes ago.
Concurrent refreshes share one read. Suspended customers are skipped. A reporting answer without an app list, or an
update health answer without an `issues` array, is a failed read and keeps the last summary. The nullable summary contains
`total`, `healthy`, `attention`, `unknown`, `openIssues`, `newestReportAt` and at most 20
`apps` with `name`, `state` and a locally generated `issue`. Missing counts are null.
A failed deployment, missing installation or open update issue needs attention. Healthy requires
a fresh, complete report with confirmed installations, no outstanding outcomes and no stale,
undated or unidentified device results. At the time of the read, the
app must have been collected in the last two days. When STYRIMP saved the summary more than a day ago, healthy apps are returned as `unknown`. Names that contain a directory or app ID become `Unknown`.
Apps removed from Intune are left out once FLYTIMP confirms the removal.

## Webhooks

In **Settings > Notifications**, a partner administrator can register an HTTPS
receiver. All routes below require the exact `Partner.Admin` role and return
`Cache-Control: no-store`. Use same-origin JSON POSTs for changes, including
an empty object where there are no fields. The base is `/api/v1/admin/webhooks`.

| Method and suffix | Behaviour |
| --- | --- |
| GET base | Returns `jobsEnabled`, `customers` (ID, name and tenant ID) and `receivers` with ID, name, host, customerId, areas, enabled, expiresAt, updatedAt, lastDelivery (last acceptance) and failingSince (first unresolved event time). |
| POST base | Create with `name` (1–100 characters), `address`, `customerId` (null for all), nonempty `areas`, optional UTC `expiresAt`. Always starts off. Returns `id`, `updatedAt` and the one-time `secret`. |
| POST /{id}/update | Replace settings including `enabled`. Omit or send null for `address` to keep it. Send the listed `updatedAt`. Another value is a stale edit and returns 409. |
| POST /{id}/rotate | Needs `updatedAt` like an update. Immediately replace the signing key and return `id`, `updatedAt` and `secret` once. |
| POST /{id}/test | Send a signed `test` immediately, even when off or jobs are stopped. No customer data, no retries. An expired receiver or suspended customer prevents the test. Returns `id` and `error` (null on success). |
| POST /{id}/delete | Needs `updatedAt` like an update. Remove the receiver and its history. |
| GET /{id}/deliveries | Newest 20 events with id, type, createdAt, attempts, nextAttemptAt, deliveredAt, failedAt and a safe lastError. |

Addresses may contain a path and query, up to 2,048 characters in total.
Credentials in the authority, fragments, redirects, proxies, loopback, link-local
and unspecified addresses are disallowed. Private network receivers are supported.
Only the host is displayed. The full address and signing key are encrypted separately
with the installation encryption key. Keep the signing key safe. Rotate it if lost.

### Event body and delivery

The body is UTF-8 JSON. For example,

```json
{"schemaVersion":1,"id":"0111463d-1844-4137-9b53-e8bd9577d98f","type":"autopilot.batch.created","occurredAt":"2026-12-29T08:30:00+00:00","customerId":"72a8fd18-334d-4ed1-95f2-d473a1196d04","area":"devices","result":"success","message":"Created a device upload."}
```

Only listed customer or partner Activity actions are eligible. Select `requests`
(license requests), `azure` (Azure requests), `licenses` (other license activity),
`devices` or `customers`. User and administrator events are excluded.
The `requests` area includes `licenses.commerce_action.reopened` with the message
“Reopened a completed license request.” The webhook omits the reason and previous verification.
The type is the action, the message is fixed, and the result is `success`, `requested`, `unknown` or
`failure` (including partial failures). `requested` means the change was
started and a later event carries its outcome. `unknown` means STYRIMP could not confirm the outcome. The customer ID is null for unscoped
events. Tests use type and area `test`. Use the read-only integration API with
its own credential for details. Names, actors, audit details and provider text
are never sent.

Delivery is retried for a limited time, can repeat and has no guaranteed order.
Deduplicate by event ID. An event that cannot be delivered within 24 hours is given
up, even without an attempt when background jobs were off that long. Use the
integration API to fill such a gap.
Only events recorded while enabled are queued. Each minute workers take up to
100 events, with a ten-second timeout per attempt. After a failure
a receiver rests until the next run, and a run starts no attempt after 40 seconds. Any 2xx succeeds. HTTP 410
turns the receiver off. Other failures retry after 1, 5, 15, 60 and 180 minutes,
then every six hours until 24 hours after the event. A longer Retry-After delays
the attempt up to six hours. Delivery stops while background jobs are off.
Turning off, replacing the address, changing customer or removing an area clears
all waiting events of the receiver.
Workers recheck expiry, scope, areas and customer status before each attempt and drop
what no longer matches. Suspending a customer drops all its earlier events for good.
The suspension itself is not sent. Completed and failed records expire
after 30 days.

### Verify before processing

STYRIMP sends `webhook-id`, `webhook-timestamp` (Unix seconds) and
`webhook-signature` (`v1,` followed by standard base64). Decode the 32 random
key bytes after `whsec_`. Sign the ID, a dot, timestamp, a dot and the exact
request body with HMAC-SHA256. This Python example takes case-insensitive
HTTP headers and the original bytes. Reject errors and false results.

```python
import base64, hashlib, hmac, json, time

def verify(headers, body, secret):
    event_id = headers["webhook-id"]
    stamp = headers["webhook-timestamp"]
    if not secret.startswith("whsec_") or abs(time.time() - int(stamp)) > 300:
        return False
    key = base64.b64decode(secret[6:], validate=True)
    signed = (event_id + "." + stamp + ".").encode("ascii") + body
    digest = hmac.new(key, signed, hashlib.sha256).digest()
    expected = "v1," + base64.b64encode(digest).decode("ascii")
    return (len(key) == 32 and hmac.compare_digest(expected, headers["webhook-signature"])
            and json.loads(body)["id"] == event_id)
```

## Microsoft partner invoices

All paths below start with `/api/v1/admin/billing/partner-invoices`. Exact
`Partner.Admin` is required. Responses are private and marked `no-store`.
Dates are ISO calendar dates, timestamps are UTC, identifiers for tenants and
customers are UUIDs. Money and quantities are JSON decimal numbers. Use decimal
arithmetic. A trailing question mark below means the value can be null.

| Method | Path | Request and result |
| --- | --- | --- |
| GET | `/sync` | Sync object |
| PUT | `/sync` | JSON `{revision, enabled}` returns the sync object |
| POST | `/sync/run` | JSON `{revision}` checks the list. Add both `invoiceNumber` and `invoiceDate` to queue a specific export. Returns 202 without a body. |
| GET | base | Invoice array, newest issue date first |
| GET | `/{number}` | `{invoice, page, total, lines}` where total is the filtered row count and lines contains up to 50 line objects ordered by lineNumber. Optional integer page starts at 1. |
| GET | `/{number}/csv` | Audited UTF-8 CSV attachment of all matching rows |
| GET | `/{number}/reconciliation` | Reconciliation object |
| GET | `/unusual?month=YYYY-MM-01` | Change report for a closed month |
| GET | `/customers/{customerId}/history` | Billed cost of one customer in two months. Optional `from` and `to` as YYYY-MM. |

Both line and CSV reads accept optional query filters `customerId`,
`tenantId`, `subscriptionId` and `chargeType` together. Charge types ignore case. Other filters are exact. CSV includes pricing currency and exchange rate. The number starts with
an ASCII letter or digit and contains up to 80 letters, digits, underscores or
hyphens. Invalid input returns 400, an unknown invoice 404 and a stale revision
409. A manual run also returns 409 during a provider delay, pending export,
one-minute cooldown or when sync or background jobs are off. Refresh sync state
after changes. The worker checks every minute. A queued request runs on the next available
tick. Automatic imports wait at least five minutes after saving an invoice before starting
the next one. Microsoft delays and outstanding usage exports still take precedence.
An accepted list check (`POST /sync/run` with only `revision`) clears the invoices
skipped after failures that UTC day. They become eligible for import one at a time.
An automatic check or a request for a specific invoice leaves the skip list in place.
Before contacting Microsoft the worker saves a five-minute recovery deadline in
`nextAttemptAt`. The result of the attempt replaces that deadline.

- Sync returns boolean `enabled`, integer `revision`, timestamps `lastAttemptAt?`,
  `lastSuccessAt?`, `nextAttemptAt?`, `pollAt?` (provider wait), and strings
  `invoiceNumber?`, `state` (off, never, waiting, running, ok, failed),
  `problem?` and `message?`. `mismatches` lists the stored invoices that are not
  verified because of the listed amount, newest issue date first, each
  `{invoiceNumber, currency, invoiceDate, listedAmount?, lineSum, comparedSum,
  difference?, wasVerified}`. The amounts are exact decimal strings, as below.
  A mismatch is not a failure: `state` and `problem` report the import alone, and
  `lastSuccessAt` does not move when such an invoice is imported. A problem remains a short code. On failure,
  `invoiceNumber` is null even when the worker keeps an operation for retry.
  Optional strings `stage?`, `reason?`, `nextStep?` and `diagnostic?` explain the
  failure. Show the message and next step together. Copy only `diagnostic` for support.
  Older failures may have no further details.
- A failure stage is `list`, `signin`, `connection`, `request`, `operation`, `manifest`,
  `download`, `file`, `rows`, `invoice`, `storing` or `unknown`. Reasons are fixed
  codes. A line reason can include a fixed field name, for example `amount.Subtotal`.
  `invoice-total.<size>.<lines>` classifies the smaller absolute difference from
  the two sums in invoice currency. Size is `small` (up to 0.05), `medium` (over
  0.05 through 1) or `large` (over 1). Lines is `one` or `several`. These bands
  do not change verification. Failure audit details retain `Problem` and include
  `stage` and `reason`. Neither the diagnostic nor the audit detail includes
  invoice values, identifiers, addresses or provider text.
- Invoice returns strings `invoiceNumber`, `currency`, date `invoiceDate`,
  integer `lineCount`, decimals `subtotal`, `tax`, `total`, timestamp
  `importedAt`, boolean `complete` (verified against the list) and string
  `matchedAmount?` (total, subtotal or null when unverified). Total takes
  precedence if both sums match. Each amendment has its own invoice number.
  Boolean `wasVerified` means that the invoice is not verified now but its lines
  were verified before the list changed. These lines are kept. String `copyOf?` is
  set on a second spelling of a number and names the row that counts. Such a row is
  counted nowhere, whatever its `complete` says, and is left out of `mismatches`.
  `listedAmount?`, `lineSum?`, `comparedSum?` and `difference?` are null for a
  verified invoice. The amounts are decimal strings with every digit, for example
  `"-0.01"`, so that no client rounds a difference to zero. Without `wasVerified`,
  `comparedSum` names the sum closer to the listed amount, `total` (also on a tie)
  or `subtotal`. With it, `comparedSum` names the sum that was verified. `lineSum`
  is that sum and `difference` is `listedAmount` minus `lineSum`, exact and in
  `currency`. After a verified invoice changed its date or currency, or when the
  kept lines add up to the new amount, `listedAmount` and `difference` are null.
- The verification of an invoice is stored as three values. Only `complete` makes
  an invoice count in history, comparison, change report, covered months and end of
  service. A version that does not know `listedAmount` reads `complete` and
  `matchedAmount` only and counts an invoice only when `complete` is true, so it
  never takes a row that is not verified for a verified one.

  | `complete` | `matchedAmount` | `listedAmount` | Meaning |
  | --- | --- | --- | --- |
  | true | total or subtotal | null | Verified |
  | false | null | null | Not verified, nothing to compare: imported by number without a listed amount, or the listed date or currency changed for lines that never added up |
  | false | null | amount | Not verified: the lines do not add up to the listed amount |
  | false | total or subtotal | null or amount | Not verified, verified before: the list changed since, and the verified lines are kept |
  | true | any | amount | Never written |

- Stored lines are replaced only by an import that adds up to the listed amount.
  An import with a mismatch stores its lines when the invoice has none. Over stored
  lines it updates the listed amount only, which is null across another date or
  currency. It fails with `invoice-total.<size>.<lines>` over a verified invoice.
  An import without a listed amount over stored lines fails with `replacement`, and
  a request for it answers 409. The import compares invoice numbers without regard
  to case, and the stored spelling is kept. One number counts once: the verified
  row, then one verified before, then the newest. A check of the list and every
  import take the verification and both marks from the other rows.
- Each stored mismatch is audited as `billing.partner_invoice.unverified` with line
  count, `Complete` false and outcome `amountMismatch`, or `storedLinesKept` when the
  stored lines stayed. Other imports are `billing.partner_invoice.imported` with
  outcome `verified` or `notListed`. A changed listed amount of stored lines is
  audited as `billing.partner_invoice.relisted` with the number of invoices, and
  extra copies as `billing.partner_invoice.invalidated` with `duplicates` true.
- Earlier versions, including 0.4.20, do not protect kept lines: their request for a
  specific invoice can replace them with an export that was never checked against a listed amount.
- Line returns `invoiceNumber`, integer `lineNumber`, `tenantId`, `customerId?`,
  strings `subscriptionId`, `productId`, `skuId`, `productName`, `skuName`,
  `chargeType`, decimals `quantity?`, `billableQuantity?`, `effectiveUnitPrice?`,
  `subtotal`, `tax`, `total`, dates `chargeStart?`, `chargeEnd?`,
  `subscriptionStart?`, `subscriptionEnd?`, strings `term`, `billingFrequency`,
  timestamp `orderDate?`, strings `creditReason`, `pricingCurrency`, decimal
  `exchangeRate?` and string `adjustment` (adjusted or empty). Missing text is empty.
- Reconciliation returns `{invoiceNumber, currency, result, reason, customers}`.
  Each customer is `{tenantId, result, reason, subscriptions}`. Each subscription
  is `{subscriptionId, result, billed?, expected?, delta?, tax?, tolerance, reason}`.
  Results are match, difference or cannotCheck. The last takes precedence.
  Delta is billed subtotal minus estimated cost. Tax is separate.
- Change report returns `{complete, reason, changes}`. Complete describes list
  coverage. Each change is `{customerId, tenantId, currency, cost?, seats?, baseline?, contributions, lines}`.
  Cost and seats, when flagged, are `{current, median, delta, reason}`. Lines
  are current contributions in descending subtotal order, each
  `{invoiceNumber, lineNumber, chargeType, subtotal, subscriptionId, productId, skuId}`.
  Baseline is the most recent prior month at the cost median. Contributions
  show nonzero subtotal changes against it by
  `{subscriptionId, productId, skuId, chargeType, delta}`, including charges
  that disappeared. With no cost baseline the array is empty.

### Billed cost history

`GET /customers/{customerId}/history?from=YYYY-MM&to=YYYY-MM` shows what Microsoft
billed the partner for one customer in two months. It reads only stored invoice
lines of verified invoices (`complete` is true). It never uses seats, price lists or
markup, estimates nothing and has no customer route or export. Give both `from` and
`to` or neither. They must be two different months of the 24 kept, `from` first, and
not later than the current UTC month. Otherwise the answer is 400. An unknown
customer returns 404. Without months, the two latest months that have verified
invoices are used.

A month is the month in which the invoice was issued (`invoiceDate`), as in the
change report. The charge period of a line plays no part. Amounts are line subtotals
before tax in the currency of the invoice. Currencies are never added or compared.

- `{customerId, from?, to?, months, rows, totals, truncated, omitted, unassigned}`.
  `from` and `to` are null when fewer than two months have verified invoices, and
  then `rows`, `totals` and `unassigned` are empty.
- `months` always lists the 24 kept months, oldest first, as `{month, state, invoices,
  unverified, currencies, soFar}`. State is `data` (at least one verified invoice),
  `unverified` (invoices exist but none is verified) or `none`. `currencies` are those
  of the verified invoices. Unverified invoices are left out of every figure.
- `rows` are empty unless both chosen months have state `data`. A row is one
  `{currency, frequency, productId, skuId, productName, skuName, from, to, difference}`.
  `frequency` is `monthly`, `once` (annual, annually, yearly, triennial or triennially,
  billed in full up front) or `other` (anything else, including none). Rows of different
  frequencies are never merged. Lines without a product or SKU ID are grouped by their names
  as well. `from` and `to` are null when that month has no verified
  invoice in the row's currency: that is no data, not zero. `difference` is `to` minus
  `from`, or null if either is null. A month with invoices in the currency but no line
  for the product has `lines` 0 and amount 0.
- A side is `{amount, lines, credit, creditLines, change, changeLines, quantity}`.
  `amount` is the sum of all lines, so credits and other charges are part of it.
  A credit is a line with a negative subtotal or a credit reason. `change` covers every
  other line whose charge type is not `new`, `renew` or `cycleCharge`, for example added
  seats or a type STYRIMP does not know. `credit` and `change` are the parts of `amount` that these lines
  contribute. `quantity` sums the billable quantity (else the quantity) of regular
  non-credit lines only, and is null when there is none.
- `totals` has one `{currency, frequency, from, to, fromLines, toLines, difference}` per
  currency and frequency, over all lines, also those beyond the rows returned.
- Rows with a difference come first, then the others, each by the absolute change, largest
  first, and limited to 500.
  `truncated` is true and `omitted` counts the products left out of the rows.
- `unassigned` lists, for each chosen month that has some,
  `{month, lines, invoices, numbers}`: lines of verified invoices that matched no customer
  in STYRIMP when they were imported, with up to five invoice numbers, most lines first. They are never
  assigned to the requested customer. Open the invoice lines to see them.

Both reads happen in one repeatable-read transaction and the answer is marked `no-store`.

## Customer invoices and accounting settings

These routes use `Cache-Control: no-store`. The [accounting bridge](ACCOUNTING.md)
has a separate [OpenAPI contract](accounting-interface.openapi.yaml). No route
places orders, takes payments or changes the accounting system.

### Settings and customer numbers

Only exact `Partner.Admin` may use `/api/v1/admin/accounting`. The console checks
the origin of writes. Send JSON up to 8 KiB. All edits and checks take the
current integer `revision`. Stale requests return 409. Every successful edit
advances the shared revision, returns `{revision}`, cancels pending reads, clears cached invoice reads and provider pauses
and writes an audit event without the token or customer number. A link change keeps `updatedAt`, so it keeps the
connection evidence and the last good read time of unchanged links.

| Method | Path under the settings route | Request and result |
| --- | --- | --- |
| GET | base | `{address, allowPrivateAddress, enabled, revision, updatedAt, tokenState, customers}` |
| PUT | base | `{revision, address, allowPrivateAddress, enabled, token?, removeToken?}` |
| POST | `/check` | `{revision}` reads only `/v1/info` and returns `{message}`. Once per minute. A wait returns 429 with `Retry-After`. An invalid service reply returns 502. |
| PUT | `/customers/{customerId}` | `{revision, number}` links a number or unlinks it with explicit null. |

`address` is an HTTPS origin or null. Both switches default to false.
`updatedAt` is the UTC time the connection settings were last saved, or null before that. `tokenState` is `missing`,
`saved`, `unreadable` or `unavailable` (storage is unconfigured). The API never
returns the token. Omitting it keeps the saved value only for the exact same
address. Send a new bearer token of up to 4,096 characters to replace it.
To remove it send `removeToken:true` and `enabled:false`. Enabling without
an address and a usable token for it returns 400. Checks require an enabled
connection. A completed check writes one administrator-only `accounting.check`
event with result `success` or `failure` and empty detail. Rate limits, local or from
the service, and replies superseded by a settings change do not record a check. Connection status
uses the newest check or successful `accounting.download` since the last settings
change. A success is current for 30 days.

Each customer has `{id, name, tenantId, status, number}`. The number is null
until linked. Use 1–128 printable ASCII characters without outer spaces,
excluding `.` and `..`. Matching is exact. Unlink an existing number before
assigning a new one. Conflicting links return 409. A suspended customer may
only be unlinked.

### Reading invoices

Use `/api/v1/customers/{customerId}/accounting` with customer scope, the
`invoices` module and `Customer.BillingReader` or `Customer.Admin`. The module
starts off independently of license and Azure billing. Staff use
`/api/v1/admin/customers/{customerId}/accounting` with exact `Partner.Admin`.
Portal choices affect customer access only. Both require an active customer.
Access and the link are checked again after a read and before a download.

- `GET /invoices` returns `{state:"ready", revision, lastGoodRead, balances, invoices}`.
  `balances` maps each currency code to its open amount. Amounts and versions
  are decimal strings. Times are UTC. A confirmed empty list is `[]`.
- Each invoice has `{id, version, number, kind, date, due, currency, total, open,
  disputed, hasDocument, payment, timing}`. Dates are ISO calendar dates.
  Kind is `Invoice` (nonnegative total) or `CreditNote`
  (nonpositive amounts). Payment is `Open`, `PartPaid`, `Paid`, `Overpaid` (negative
  open amount), `CreditNote` or `Cancelled`. Timing is `Upcoming`, `Today`,
  `Overdue` or `NotApplicable`.
- `GET /balances` returns the same complete read without the invoice array.
- When data cannot be shown, either list route returns `{state, message,
  lastGoodRead, invoices:null, balances:null}`. State is `disabled`, `unlinked`,
  `unreadable` or `changed` (reload the page). The last good time may be null.
  Only 429 and 503 can set a provider pause, capped at 15 minutes. A read
  has 60 seconds including pagination and download. The last good time is
  the earlier snapshot capped at server time, allowing 60 seconds of clock skew
  ahead. Never treat an unknown amount as zero.
- `GET /document?id=…&version=…&revision=…` takes the URL-encoded ID, listed
  version and settings revision from the invoice response. It rereads the
  list and verifies the PDF against the customer, ID and version. A mismatch
  or unavailable file returns 409. Success records an audit event and sends
  `application/pdf` as attachment `document.pdf` with `X-Content-Type-Options:
  nosniff`. PDFs are never cached. The `accounting.download` audit contains
  `revision`, `version` and `documentIdSha256`, the lowercase SHA-256 hex digest
  of the exact UTF-8 document ID. See [matching downloads](ACCOUNTING.md).
