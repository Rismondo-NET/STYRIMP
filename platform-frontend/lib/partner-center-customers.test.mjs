import assert from "node:assert/strict"
import test from "node:test"
import { discoveryPage } from "../components/preview/discovery-page.ts"

const items = [
  { tenantId: "00000000-0000-0000-0000-000000000001", name: "Cedar", domain: "cedar.example", customerId: "local", status: "suspended", possibleDuplicate: true },
  { tenantId: "00000000-0000-0000-0000-000000000002", name: "Cedar", domain: "east.example", relationship: "reseller, advisor", possibleDuplicate: true },
  { tenantId: "00000000-0000-0000-0000-000000000003", name: null, domain: null },
]

test("discovery counts overlapping categories within search and filters", () => {
  const view = (search, category = "", status = "", relationship = "") => discoveryPage("?" + new URLSearchParams({ search, view: category, status, relationship }), items)
  assert.deepEqual(view(" CEDAR ", "other").counts, { "": 2, local: 1, other: 1, duplicates: 2 })
  assert.equal(view("east.EXAMPLE", "duplicates").items[0].id, items[1].tenantId)
  assert.equal(view("000003").items[0].id, items[2].tenantId)
  assert.equal(view("", "local", "suspended").items.length, 1)
  assert.equal(view("", "local", "", "advisor").items.length, 0)
  assert.equal(view("", "other", "", "advisor").items.length, 1)
  assert.equal(view("", "other", "", "reseller").items.length, 1)
})
