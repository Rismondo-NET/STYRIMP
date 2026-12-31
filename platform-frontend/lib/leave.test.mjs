import test from "node:test"
import assert from "node:assert/strict"
import { linkDestination, requestLeave, watchLeave } from "./leave.ts"
import { blank, editRow, hasDeviceDetails, insertRows } from "./registration.ts"

test("group defaults, unused rows, erased input and empty lists do not warn", () => {
  const row = blank("serial")
  assert.equal(hasDeviceDetails([], ""), false)
  assert.equal(hasDeviceDetails([row, blank("serial", { manufacturer: "Device", model: "Example" })], ""), false)
  assert.equal(hasDeviceDetails([editRow(row, { serialNumber: "" })], ""), false)
  assert.ok(hasDeviceDetails([row], "New group"))
  for (const field of ["serialNumber", "manufacturer", "model", "windowsProductId", "hardwareHash", "groupTag"])
    assert.ok(hasDeviceDetails([editRow(row, { [field]: "X" })], ""))
  assert.ok(hasDeviceDetails(insertRows([], "Hardware Hash\nAAA=", "serial").rows, ""))
})

test("only navigation that leaves this document needs a decision", () => {
  const current = { href: "https://example.invalid/devices" }
  const link = { href: current.href + "?customerId=other", hasAttribute: () => false }
  const click = { button: 0 }
  assert.equal(linkDestination(click, link, current), link.href)
  assert.equal(linkDestination(click, { ...link, href: current.href }, current), current.href)
  for (const change of [{ button: 1 }, { ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { altKey: true }, { defaultPrevented: true }])
    assert.equal(linkDestination({ ...click, ...change }, link, current), undefined)
  for (const change of [{ target: "_blank" }, { hasAttribute: () => true }, { href: current.href + "#content" }, { href: "mailto:test@example.invalid" }])
    assert.equal(linkDestination(click, { ...link, ...change }, current), undefined)
})

test("imperative navigation and Back wait for a decision, then unload proceeds without a second prompt", () => {
  globalThis.window = new EventTarget()
  globalThis.document = new EventTarget()
  const visits = [], decisions = []
  const unload = () => window.dispatchEvent(new Event("beforeunload", { cancelable: true }))
  window.navigation = Object.assign(new EventTarget(), { traverseTo: key => visits.push(key) })
  const traverse = changes => window.navigation.dispatchEvent(Object.assign(new Event("navigate", { cancelable: true }),
    { navigationType: "traverse", destination: { key: "first" } }, changes))
  const stop = watchLeave(action => decisions.push(action))
  try {
    assert.equal(unload(), false)
    requestLeave(() => visits.push("other"))
    assert.deepEqual(visits, [])
    decisions.pop() // Keep editing
    assert.ok(traverse({ hashChange: true }))
    assert.ok(traverse({ navigationType: "reload" }))
    assert.equal(traverse(), false)
    assert.equal(decisions.length, 1)
    assert.deepEqual(visits, [])
    stop()
    decisions.pop()()
    assert.ok(unload())
    requestLeave(() => visits.push("next"))
    assert.deepEqual(visits, ["first", "next"])
  } finally {
    stop()
    delete globalThis.window
    delete globalThis.document
  }
})
