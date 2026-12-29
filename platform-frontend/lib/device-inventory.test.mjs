import test from "node:test"
import assert from "node:assert/strict"
import { buildFilteredDevices, bySerial, deviceChoices, EMPTY_FILTERS, getRegistrationIdentity, matchesDeviceViewTab } from "./device-inventory.ts"
import { sortRows } from "./inventory-table.ts"

const device = { serialNumber: "A", model: "Notebook", manufacturer: "Example", deviceGroupName: "Office", deviceGroupId: "group-id" }

test("search includes all identity and group fields, choices use exact values", () => {
  const devices = [device, { ...device, model: "Notebook 2" }, { ...device, model: null }]
  for (const term of Object.values(device)) {
    assert.ok(buildFilteredDevices(devices, { ...EMPTY_FILTERS, search: term.toUpperCase() }).includes(device))
  }
  assert.deepEqual(deviceChoices(devices, "model"), { Notebook: "Notebook", "Notebook 2": "Notebook 2" })
  assert.deepEqual(buildFilteredDevices(devices, { ...EMPTY_FILTERS, model: "Notebook" }), [device])
  assert.deepEqual(buildFilteredDevices(devices, { ...EMPTY_FILTERS, deviceGroupId: "another" }), [])
})

test("assignment overlaps registration categories and missing serial is not a tuple", () => {
  const assigned = { ...device, profileId: "assigned" }
  assert.equal(matchesDeviceViewTab(assigned, "assigned"), true)
  assert.equal(matchesDeviceViewTab(assigned, "oem"), true)
  assert.equal(matchesDeviceViewTab({ ...assigned, serialNumber: "" }, "oem"), false)
  const key = { ...assigned, productKeyPresent: true }
  assert.equal(matchesDeviceViewTab(key, "oem"), false)
  assert.equal(matchesDeviceViewTab(key, "identity"), true)
  assert.equal(getRegistrationIdentity(key).label, "Windows product ID")
})

test("newest upload first, with descending serial for ties", () => {
  const devices = [{ serialNumber: "Z", uploaded: 1 }, { serialNumber: "A", uploaded: 2 }, { serialNumber: "B", uploaded: 2 }]
  assert.deepEqual(sortRows(bySerial(devices, true), d => d.uploaded, true).map(d => d.serialNumber), ["B", "A", "Z"])
})
