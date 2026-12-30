import test from "node:test"
import assert from "node:assert/strict"
import { externalSteps, openWork, requestExport, syncAge, termEnd } from "./end-service.ts"
import { createCustomerFixtureRequest } from "../components/preview/customer-request.ts"

test("saved inventory has a timestamp, a 48 hour limit and inclusive UTC end dates", () => {
  const now = "2026-04-20T18:00:00Z"
  assert.match(syncAge(now, "2026-04-18T18:00:00Z"), /^48 hours ago · 18.04.2026/)
  for (const at of [undefined, "2026-04-18T17:59:59Z", "2026-04-20T18:10:00Z", "invalid"]) assert.match(syncAge(now, at), /^Unknown/)
  assert.match(syncAge(now, now, true), /failed/)
  assert.equal(termEnd("2026-12-31T23:59:59Z"), "31.12.2026")
  assert.equal(termEnd("9999-12-31T23:59:59Z"), "No end date")
  assert.equal(termEnd(null), "Unknown end date")
})

test("open work includes failed requests and unresolved device outcomes independently", () => {
  const requests = { waiting: 0, approved: 0, other: 0 }
  assert.equal(openWork({ requests }), false)
  for (const key of Object.keys(requests)) assert.equal(openWork({ requests: { ...requests, [key]: 1 } }), true)
  assert.equal(openWork({ changes: 1 }), true)
  assert.equal(openWork({ quotations: 1 }), true)
  assert.equal(openWork({ operations: { running: 0, unknown: 1 } }), true)
  const url = new URL(requestExport("one"), "https://example.test")
  assert.equal(url.pathname, "/api/v1/admin/customers/one/licenses/actions/export")
  assert.equal(url.searchParams.get("status"), "all")
  assert.ok(url.searchParams.get("columns").includes("renewalDate"))
})

test("demo confirmations are reversible, versioned and scoped to the selected customer", async () => {
  const send = createCustomerFixtureRequest([{ id: "one" }, { id: "two" }], {})
  const path = id => "/api/v1/admin/customers/" + id + "/end-service"
  const read = async id => (await send(path(id))).json()
  const change = (step, confirmed, revision) => send(path("one") + "/confirmation", { method: "POST", body: JSON.stringify({ step, confirmed, revision }) })
  for (const [step] of externalSteps) {
    const saved = await (await change(step, true, null)).json()
    assert.equal((await change(step, true, null)).status, 409)
    assert.equal((await change(step, false, saved.revision)).status, 200)
  }
  assert.equal((await read("one")).confirmations.filter(row => row.confirmed).length, 0)
  assert.deepEqual((await read("two")).confirmations, [])
  await send("/api/admin/customers/one/suspend", { method: "POST" })
  assert.equal((await read("one")).confirmations.length, externalSteps.length)
  await send("/api/v1/admin/customers/one/reactivate", { method: "POST" })
  assert.deepEqual((await read("one")).confirmations, [])
  assert.equal((await change("consent", true, null)).status, 200)
})
