import assert from "node:assert/strict"
import test from "node:test"
import { customerName } from "./webhooks.ts"

test("customers with the same name are told apart by their tenant", () => {
  const customers = [
    { id: "1", name: "Example", tenantId: "tenant-1" },
    { id: "2", name: "example ", tenantId: "tenant-2" },
    { id: "3", name: "Other", tenantId: "tenant-3" },
    { id: "5", name: "All customers", tenantId: "tenant-5" },
  ]
  assert.equal(customerName(customers, "1"), "Example (tenant-1)")
  assert.match(customerName(customers, "2"), /tenant-2/)
  assert.equal(customerName(customers, "3"), "Other")
  assert.equal(customerName(customers, "5"), "All customers (tenant-5)")
  assert.equal(customerName(customers, "4"), "Unknown customer")
})
