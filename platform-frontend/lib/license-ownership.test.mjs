import assert from "node:assert/strict"
import test from "node:test"
import { resolveCatalogOwnership } from "../components/licenses/catalog.ts"

const offer = { id: "o", kind: "seat_based", category: "security", skuId: "SKU-1" }
const owned = (status) => [{ id: "s", partnerCenterSubscriptionId: "s", skuPartNumber: "SKU-1", friendlyName: "Product", status }]

test("only a subscription Microsoft still lists counts as owned", () => {
  assert.equal(resolveCatalogOwnership(offer, owned("active")).state, "owned")
  for (const status of ["not_returned", "deleted"]) assert.equal(resolveCatalogOwnership(offer, owned(status)).state, "not_owned")
})
