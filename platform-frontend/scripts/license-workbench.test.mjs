import { lookupSubscriptions } from "../components/licenses/subscription-lookup.ts"
import test from "node:test"
import assert from "node:assert/strict"
import { draftKeys, dropLegacyDrafts, readDrafts, saveDrafts } from "../components/licenses/draft-storage.ts"
import { subscriptionChanges, exportPath } from "../components/licenses/subscription-status.ts"

test("drafts are private to the user, tenant and audience, and unowned drafts are discarded", () => {
  const saved = new Map()
  const storage = { getItem: key => saved.get(key), setItem: (key, value) => saved.set(key, value), removeItem: key => saved.delete(key) }
  const keys = draftKeys("customer", "tenant", "user")
  const drafts = [{ id: "item", actionType: "buy", targetSkuId: "sku", confirmationNote: "Owned note" }]
  storage.setItem("licenses-basket:customer:tenant", JSON.stringify(drafts))
  assert.deepEqual(readDrafts(storage, keys), [])
  assert.equal(saved.size, 1, "reading changes nothing")
  dropLegacyDrafts(storage, keys)
  assert.equal(saved.size, 0)
  saveDrafts(storage, keys.owned, drafts)
  for (const other of [draftKeys("admin", "tenant", "user"), draftKeys("customer", "tenant", "other"),
    draftKeys("customer", "second", "user"), draftKeys("customer", "tenant", "")])
    assert.deepEqual(readDrafts(storage, other), [])
  assert.deepEqual(readDrafts(storage, keys), drafts)
  saveDrafts(storage, keys.owned, [])
  assert.equal(saved.size, 0)
})

test("a seat reading never reaches browser storage and is removed from stored carts", () => {
  const saved = new Map()
  const storage = { getItem: key => saved.get(key), setItem: (key, value) => saved.set(key, value), removeItem: key => saved.delete(key) }
  const keys = draftKeys("admin", "tenant", "user")
  const plain = { id: "item", actionType: "change_quantity", targetSkuId: "sku", requestedQuantity: "6" }
  const typed = { ...plain, assignedSeats: "8", assignedSeatsDate: "15.01.2027", assignedSeatsTime: "12:00", assignedSeatsInstant: "2027-01-15T11:00:00.000Z" }
  saveDrafts(storage, keys.owned, [typed])
  assert.deepEqual(JSON.parse(saved.get(keys.owned)), [plain])
  assert.equal(typed.assignedSeats, "8", "the cart in memory keeps it")
  storage.setItem(keys.owned, JSON.stringify([typed]))
  assert.deepEqual(readDrafts(storage, keys), [plain])
  assert.deepEqual(JSON.parse(saved.get(keys.owned)), [plain])
})

test("a cart with a stored reading opens even when the browser refuses to store the cleaned cart", () => {
  const plain = { id: "item", actionType: "change_quantity", targetSkuId: "sku" }
  const keys = draftKeys("admin", "tenant", "user")
  const storage = { getItem: () => JSON.stringify([{ ...plain, assignedSeats: "8" }]), setItem() { throw new Error("full") }, removeItem() {} }
  assert.deepEqual(readDrafts(storage, keys), [plain])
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

test("saved subscription checks deduplicate, encode and bound every batch and reject incomplete reads", async () => {
  const ids = Array.from({ length: 103 }, (_, n) => "id&=" + n)
  const sizes = []
  const send = async path => {
    const batch = new URL(path, "https://example.test").searchParams.getAll("id")
    sizes.push(batch.length)
    return Response.json(batch.map(partnerCenterSubscriptionId => ({ partnerCenterSubscriptionId })))
  }
  const signal = new AbortController().signal
  const rows = await lookupSubscriptions("/subscriptions", [...ids, ids[0]], send, signal)
  assert.deepEqual(rows.map(row => row.partnerCenterSubscriptionId), ids)
  assert.deepEqual(sizes, [50, 50, 3])
  await assert.rejects(lookupSubscriptions("/subscriptions", ids,
    path => path.includes("id%26%3D50") ? new Response(null, { status: 503 }) : send(path), signal))
  await assert.rejects(lookupSubscriptions("/subscriptions", ids, () => Response.json({}), signal))
})
