import assert from "node:assert/strict"
import test from "node:test"
import { selectCustomer, customerCookie, requestedCustomer } from "./customer-selection.ts"

const customers = [{ id: "aaaa-1" }, { id: "bbbb-2" }]

test("only a page opened without a customer falls back to the first one", () => {
  for (const requested of [undefined, null, ""]) assert.equal(selectCustomer(customers, requested).customer, customers[0])
})

test("the requested customer is found whatever the case of its ID", () => {
  assert.equal(selectCustomer(customers, "BBBB-2").customer, customers[1])
})

test("a requested customer that is missing is never replaced by another", () => {
  for (const requested of ["cccc-3", "bbbb", ["aaaa-1", "bbbb-2"]]) assert.deepEqual(selectCustomer(customers, requested), { customer: null, problem: "unknown" })
})

test("a failed list and an empty list are different problems", () => {
  assert.equal(selectCustomer(null, "aaaa-1").problem, "failed")
  assert.equal(selectCustomer([], "aaaa-1").problem, "empty")
})

test("saved selection is per user, subordinate to the address and revalidated every time", () => {
  const cookies = `other=1; ${customerCookie("user-a")}=bbbb-2`
  const choose = (user, address) => selectCustomer(customers, requestedCustomer(user, address, cookies))
  assert.equal(choose("user-a").customer, customers[1])
  assert.equal(choose("user-b").customer, customers[0])
  assert.equal(choose("user-a", "AAAA-1").customer, customers[0])
  for (const invalid of ["missing", "all", "", ["aaaa-1", "bbbb-2"]]) assert.equal(choose("user-a", invalid).problem, "unknown")
  assert.equal(selectCustomer(customers.slice(0, 1), requestedCustomer("user-a", undefined, cookies)).problem, "unknown")
})
