import test from "node:test"
import assert from "node:assert/strict"
import { DEFAULT_SUBSCRIPTION_FILTER, isDeletedStatus, isHistoricalStatus, matchesSubscriptionStatus } from "../components/licenses/subscription-status.ts"

test("subscriptions default to Active and exclude deleted and ended records", () => {
  assert.equal(DEFAULT_SUBSCRIPTION_FILTER, "active")
  assert.equal(matchesSubscriptionStatus(" Active "), true)
  for (const status of ["deleted", "expired", "cancelled", "canceled", "ended", "historical", "suspended", "unknown", null]) {
    assert.equal(matchesSubscriptionStatus(status), false, String(status))
  }
})

test("deleted subscriptions appear only when Deleted or All is selected", () => {
  for (const filter of ["active", "suspended", "deleted", "all"]) {
    assert.equal(matchesSubscriptionStatus("DELETED", filter), ["deleted", "all"].includes(filter))
  }
  assert.equal(matchesSubscriptionStatus("expired", "deleted"), false)
  assert.equal(matchesSubscriptionStatus("expired", "all"), true)
})

test("Suspended is a current status rather than an ended subscription", () => {
  assert.equal(isHistoricalStatus("suspended"), false)
  assert.equal(matchesSubscriptionStatus("suspended", "suspended"), true)
  assert.equal(matchesSubscriptionStatus("active", "suspended"), false)
  for (const status of ["deleted", "expired", "cancelled", "canceled", "ended", "historical", "ended_by_provider"]) {
    assert.equal(isHistoricalStatus(status), true, status)
  }
})

test("header counts exclude deleted while retaining suspended subscriptions", () => {
  const statuses = ["active", "suspended", "deleted", " DELETED "]
  assert.equal(statuses.filter(status => !isDeletedStatus(status)).length, 2)
})
