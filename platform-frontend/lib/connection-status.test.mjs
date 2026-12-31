import assert from "node:assert/strict"
import test from "node:test"
import { connectionLinks, connectionRows, destinations, stateVariant, statusPath } from "./connection-status.ts"
import { buildCommands } from "./navigation.ts"
import { canProxySettings, settingsLimit } from "./settings-access.ts"
import { filterSettings } from "./settings-catalogue.ts"

test("only exact partner administrators can find and read connection status", () => {
  const request = new Request("https://example.test" + statusPath)
  assert.ok(settingsLimit(request.url))
  const find = (variant, role) => buildCommands({ variant, roles: [role], customerId: "a&b" })
    .find(item => item.label === "Connection status")
  for (const role of ["Customer.Admin", "Partner.DeviceOperator", "partner.admin"]) {
    assert.equal(find("admin", role), undefined)
    assert.equal(canProxySettings(request, "GET", [role]), false)
  }
  assert.equal(find("customer", "Partner.Admin"), undefined)
  assert.equal(find("admin", "Partner.Admin").href, "/msp/settings/connection-status?customerId=a%26b")
  assert.equal(canProxySettings(request, "GET", ["Partner.Admin"]), true)
  assert.equal(filterSettings("connection status")[0].items[0].key, "connectionStatus")
})

test("recovery links keep the selected customer and use the matching billing tab or setting", () => {
  for (const preview of [true, false]) {
    const links = connectionLinks("a&b", preview)
    for (const key of Object.keys(destinations)) {
      assert.ok(links[key].startsWith(preview ? "/preview/" : "/msp/"))
      assert.equal(new URL(links[key], "https://example.test").searchParams.get("customerId"), "a&b")
    }
    assert.ok(links.webhooks.endsWith("#webhooks"))
    assert.ok(links.usage.endsWith("&tab=usage"))
  }
  assert.equal(connectionLinks(null, false).invoices, "/msp/billing?tab=invoices")
})

test("missing, empty and partial results stay distinct and only confirmed success is green", () => {
  assert.equal(connectionRows(null), null)
  assert.deepEqual(connectionRows({ rows: [] }), [])
  const rows = connectionRows({ rows: ["Needs attention", "Not verified", "Waiting", "Working", "Off"].map(state =>
    ({ name: state, status: { state, lastSuccessAt: null } })) })
  assert.deepEqual(rows.map(row => stateVariant(row.status.state)), ["destructive", "neutral", "pending", "success", "neutral"])
  assert.equal(rows[1].status.lastSuccessAt, null)
  assert.equal(rows[1].status.affectedCount, undefined)
})
