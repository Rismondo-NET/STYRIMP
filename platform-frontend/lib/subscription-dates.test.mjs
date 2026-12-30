import assert from "node:assert/strict"
import test from "node:test"
import { cancellationLabel, changeNotice, matchesRenewal, renewalLabel, renewalSort } from "./subscription-dates.ts"
import { exportPath } from "../components/licenses/subscription-status.ts"

const now = Date.parse("2026-03-01T22:59:59Z")
const item = { status: "active", quantity: 6, termDuration: "P1Y", autoRenewEnabled: true,
  lastSeenAt: "2026-03-01T20:00:00Z", termEnd: "2026-03-31T21:59:59Z", cancellationAllowedUntilDate: "2026-03-01T23:00:00Z" }

test("renewal and cancellation labels use Vienna time and distinguish missing and unlimited terms", () => {
  assert.equal(renewalLabel(item), "Term ends 31.03.2026 · Auto-renew on")
  assert.equal(renewalLabel({ ...item, autoRenewEnabled: false }), "Term ends 31.03.2026 · Auto-renew off")
  assert.equal(renewalLabel({ termEnd: "2026-06-30T22:00:00Z" }), "Term ends 01.07.2026")
  assert.equal(renewalLabel({ noEndDate: true }), "No end date")
  assert.equal(renewalLabel({}), "Unknown")
  assert.equal(renewalSort({}), null)
  assert.equal(renewalSort({ noEndDate: true }), null)
  assert.ok(renewalSort(item) < renewalSort({ termEnd: "2026-04-01T00:00:00Z" }))
  assert.equal(cancellationLabel(item, now), "Can be cancelled until 02.03.2026, 00:00")
  assert.equal(cancellationLabel(item, now + 1000), "Cancellation period ended")
  assert.equal(cancellationLabel({ ...item, cancellationAllowedUntilDate: "bad" }, now), "Cancellation deadline unknown")
  for (const lastSeenAt of ["2026-02-27T22:59:58Z", undefined])
    assert.equal(cancellationLabel({ ...item, lastSeenAt }, now), "Cancellation deadline out of date")
  assert.equal(cancellationLabel({ noEndDate: true }, now), null)
  assert.equal(cancellationLabel({}, now), null)
})

test("cart timing is advisory for cancellation and reductions only", () => {
  assert.match(changeNotice(item, "change_quantity", "5", now), /02.03.2026, 00:00.*separate seven-day rule/)
  assert.match(changeNotice(item, "cancel", "", now + 1000), /ended.*usually.*renewal.*partner/)
  assert.match(changeNotice({}, "cancel", "", now), /unknown/)
  assert.match(changeNotice({ ...item, lastSeenAt: "2026-02-20T00:00:00Z" }, "cancel", "", now), /^The cancellation deadline is out of date\. The partner/)
  assert.equal(changeNotice(item, "change_quantity", "7", now), null)
  assert.equal(changeNotice(item, "suspend", "2", now), null)
})

test("filters compare calendar days across daylight saving and match the alert subsets", () => {
  assert.ok(matchesRenewal(item, "30", now))
  assert.ok(matchesRenewal(item, "renewing", now))
  assert.ok(matchesRenewal({ ...item, autoRenewEnabled: false, termDuration: "P1M" }, "ending", now))
  for (const patch of [{ termDuration: "P1M" }, { termDuration: null }, { autoRenewEnabled: null }, { isAzurePlan: true },
    { status: "suspended" }, { status: "not_returned" }, { termEnd: null }, { termEnd: "2026-02-28T00:00:00Z" },
    { termEnd: "2026-03-31T22:00:00Z" }]) assert.equal(matchesRenewal({ ...item, ...patch }, "renewing", now), false)
  const later = { ...item, termEnd: "2026-05-01" }
  assert.equal(matchesRenewal(later, "60", now), false)
  assert.equal(matchesRenewal(later, "90", now), true)
  assert.match(exportPath("customer", "active", "studio", "ending"), /renewal=ending/)
})
