import test from "node:test"
import assert from "node:assert/strict"
import { draftKeys, readDrafts, saveDrafts } from "../components/licenses/draft-storage.ts"
import { subscriptionChanges, exportPath } from "../components/licenses/subscription-status.ts"

test("drafts are private to the user, tenant and audience, and unowned drafts are discarded", () => {
  const saved = new Map()
  const storage = { getItem: key => saved.get(key), setItem: (key, value) => saved.set(key, value), removeItem: key => saved.delete(key) }
  const keys = draftKeys("customer", "tenant", "user")
  const drafts = [{ id: "item", actionType: "buy", targetSkuId: "sku", confirmationNote: "Owned note" }]
  storage.setItem("licenses-basket:customer:tenant", JSON.stringify(drafts))
  assert.deepEqual(readDrafts(storage, keys), [])
  assert.equal(saved.size, 0)
  saveDrafts(storage, keys.owned, drafts)
  for (const other of [draftKeys("admin", "tenant", "user"), draftKeys("customer", "tenant", "other"),
    draftKeys("customer", "second", "user"), draftKeys("customer", "tenant", "")])
    assert.deepEqual(readDrafts(storage, other), [])
  assert.deepEqual(readDrafts(storage, keys), drafts)
  saveDrafts(storage, keys.owned, [])
  assert.equal(saved.size, 0)
})

test("subscription changes follow the current status in both editors", () => {
  assert.deepEqual(subscriptionChanges(" Active "), ["change_quantity", "suspend", "cancel"])
  assert.deepEqual(subscriptionChanges(" Active ", true), ["suspend", "cancel"])
  assert.deepEqual(subscriptionChanges("SUSPENDED"), ["reactivate"])
  for (const status of [null, "unknown", "ended", "not_returned", "deleted"]) assert.deepEqual(subscriptionChanges(status), [])
})

test("customer export always specifies scope and carries visible subscription filters", () => {
  assert.equal(exportPath("example"), "/api/v1/admin/licenses/export?customerId=example")
  const url = new URL(exportPath("a&b", "suspended", " Test & more "), "https://example.test")
  assert.deepEqual(Object.fromEntries(url.searchParams), { customerId: "a&b", status: "suspended", search: "Test & more" })
})
