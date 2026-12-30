import assert from "node:assert/strict"
import { test } from "node:test"
import { customerSearchEnabled, filterSwitcherCustomers, switchedAddress } from "./customer-switcher.ts"

const customers = [
  { id: "one", name: "Contoso Services", tenantId: "00000000-0000-0000-0000-000000000001", status: "active" },
  { id: "two", name: "Fabrikam Services", tenantId: "00000000-0000-0000-0000-000000000002", status: "suspended" },
  { id: "three", name: "Woodgrove Bank", tenantId: "00000000-0000-0000-0000-000000000003", status: "deleted" },
]

test("search is offered at once, and for a known list only above six customers", () => {
  assert.equal(customerSearchEnabled(undefined), true)
  assert.equal(customerSearchEnabled(6), false)
  assert.equal(customerSearchEnabled(7), true)
})

test("search matches names and tenant IDs case-insensitively without hiding inactive customers", () => {
  assert.deepEqual(filterSwitcherCustomers(customers, "  SERVICES "), customers.slice(0, 2))
  assert.deepEqual(filterSwitcherCustomers(customers, "000000000003"), [customers[2]])
  assert.deepEqual(filterSwitcherCustomers(customers, " "), customers)
  assert.deepEqual(filterSwitcherCustomers(customers, "missing"), [])
})

test("switching the customer stays on the page and leaves the first customer's request behind", () => {
  const params = new URLSearchParams("customerId=a&tab=subscriptions&requestId=r1&status=suspended&upload=single")
  assert.equal(switchedAddress("/msp/licenses", params, "b&c"), "/msp/licenses?customerId=b%26c&tab=subscriptions&status=suspended")
  assert.equal(switchedAddress("/msp/orders", new URLSearchParams("status=all&type=buy&requestId=r1"), "b"), "/msp/orders?customerId=b&status=all&type=buy")
  assert.equal(switchedAddress("/msp/billing", new URLSearchParams("tab=invoices&view=history&from=2026-10"), "b"), "/msp/billing?customerId=b&tab=invoices&view=history&from=2026-10")
  assert.equal(switchedAddress("/msp/customers", new URLSearchParams(), "b"), "/msp/customer?customerId=b")
  assert.equal(switchedAddress("/msp/customer", new URLSearchParams(), "b"), "/msp/customer?customerId=b")
})
