import assert from "node:assert/strict"
import test from "node:test"
import { buildSingleDeviceCsv, SINGLE_DEVICE_CSV_HEADER } from "./single-device.ts"

const form = { serialNumber: " SN-1 ", windowsProductId: "PKID", hardwareHash: "HASH", manufacturer: "Example, Inc.", model: '14" Model' }
const row = (mode) => buildSingleDeviceCsv(form, mode).split("\n").slice(1).join("\n")

test("only the chosen identity is sent, whatever else was typed before", () => {
  assert.equal(row("hardwareHash"), ",,HASH,,")
  assert.equal(row("windowsProductId"), ",PKID,,,")
  assert.equal(row("serial"), 'SN-1,,,"Example, Inc.","14"" Model"')
})

test("the header matches the documented CSV columns", () => {
  assert.equal(buildSingleDeviceCsv(form, "serial").split("\n")[0], SINGLE_DEVICE_CSV_HEADER)
  assert.equal(SINGLE_DEVICE_CSV_HEADER.split(",").length, 5)
})
