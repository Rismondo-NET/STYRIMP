import test from "node:test"
import assert from "node:assert/strict"
import { blank, decodeCsv, editRow, insertRows, registrationCsv, refusals, validate } from "./registration.ts"

const read = text => insertRows([], text, "serial").rows
test("multiple identities, group tag, exact OEM whitespace, formulas and quoted newlines survive the wire CSV", () => {
  const rows = read('\uFEFFGroup Tag;Model;Manufacturer;Serial number;Hardware Hash;Windows Product ID\r\n"=A1";"14""\r\nMax";" Maker, Inc. ";0001;+AA;@001')
  assert.equal(rows[0].mode, "hardwareHash")
  assert.equal(registrationCsv(rows).split("\r\n").slice(1).join("\r\n"), '0001,@001,+AA," Maker, Inc. ","14""\r\nMax",=A1')
  assert.equal(registrationCsv(read(registrationCsv(rows))), registrationCsv(rows))
})
test("typing or pasting over an imported identity drops stale identifiers but keeps the tag", () => {
  const rows = read("Hardware Hash,Serial number,Manufacturer,Model,Windows Product ID,Group Tag\nH1,S1,M,X,P1,Tag")
  const typed = editRow(rows[0], { hardwareHash: "H2" })
  const pasted = insertRows(rows, "H2", "serial", { index: 0, column: 0 }).rows[0]
  for (const row of [typed, pasted]) {
    assert.equal(registrationCsv([row]).split("\r\n")[1], ",,H2,,,Tag")
    assert.equal(row.cleared, true)
  }
  assert.equal(rows[0].serialNumber, "S1")
})
test("duplicate checks use only the strongest identity and ignore case only for product IDs", () => {
  const rows = read("Hardware Hash,Windows Product ID,Serial number,Manufacturer,Model\nAA,X,1,M,S\naa,x,1,M,S\n,x,,,\n,X,,,\n,,1,M,S\n,,1,m,S\n,,1,M,S\n,,1,M,")
  assert.deepEqual(validate(rows).map(check => check.message), ["", "", "Duplicate", "Duplicate", "Duplicate", "", "Duplicate", "Model missing"])
})
test("refusal row numbers count records including the header, skipping unused slots and embedded line breaks", () => {
  const rows = read('Hardware Hash\n"A\nB"\nC')
  rows.splice(1, 0, blank("serial"))
  assert.deepEqual(refusals(rows, [{ rowNumber: 3, message: "Conflict" }], "").map(row => row.refusal), [undefined, undefined, "Conflict"])
  assert.ok(refusals(rows, [], "Partner Center could not find this device").every(row => !row.refusal))
})
test("paste into a non-first cell is atomic even when a later row is too wide", () => {
  const rows = read("Serial number,Manufacturer,Model\n1,M,S")
  const at = { index: 0, column: 1 }
  assert.throws(() => insertRows(rows, "X\tY\nA\tB\tC", "serial", at), /fit/)
  assert.equal(rows[0].manufacturer, "M")
  assert.equal(insertRows(rows, "X\tY", "serial", at).rows[0].model, "Y")
  assert.throws(() => insertRows(rows, "a\n".repeat(5001), "serial", at), /5,000/)
})
test("CSV import rejects malformed or ambiguous columns and handles legacy encoding", () => {
  assert.throws(() => read('Hardware Hash\n"abc'), /quotation/)
  assert.throws(() => read("Hardware hash,Unknown\nA,B"), /^Error: Column "Unknown" is not supported\. Use the template\. No rows changed\.$/)
  assert.throws(() => read("Hardware hash,Colour,Size\nA,B,C"), /Columns "Colour", "Size" are not supported/)
  assert.throws(() => read("Model,Device model\nA,B"), /Column "Model" appears more than once/)
  assert.equal(decodeCsv(Uint8Array.of(0x80, 0xe9).buffer), "€é")
  assert.throws(() => decodeCsv(Uint8Array.of(0x81).buffer), /UTF-8/)
})

test("headed Excel paste appends new devices without merging identifiers", () => {
  const rows = read("Hardware Hash,Group Tag\nAbC,Lab")
  const result = insertRows(rows, "Model\tSerial number\tManufacturer\nX\t001\tMaker", "serial", { index: 0, column: 0 })
  assert.deepEqual(registrationCsv(result.rows).split("\r\n").slice(1), [",,AbC,,,Lab", "001,,,Maker,X,"])
})

test("one refusal without row details can be attributed only for a single submitted device", () => {
  const message = "Partner Center could not find this device."
  const rows = [blank("serial"), ...read("Windows Product ID\n001")]
  assert.equal(refusals(rows, undefined, message)[1].refusal, message)
  assert.equal(refusals(rows, undefined, "Check access.")[1].refusal, undefined)
})

test("a headerless paste cannot cross identity methods in either direction", () => {
  const rows = read("Hardware Hash,Serial number,Manufacturer,Model\nHash,,,\n,001,Maker,Model")
  for (const list of [rows, rows.slice().reverse()]) {
    const before = registrationCsv(list)
    assert.throws(() => insertRows(list, "001\n002", list[0].mode, { index: 0, column: 0 }), /different identification/)
    assert.equal(registrationCsv(list), before)
  }
})

test("empty header columns are harmless only when empty, and ignored user assignments are reported", () => {
  const result = insertRows([], "Hardware Hash,,Assigned User,\nHash,,Example,", "serial")
  assert.equal(result.assignedUser, true)
  assert.equal(registrationCsv(result.rows).split("\r\n")[1], ",,Hash,,,")
  assert.throws(() => read("Hardware Hash,\nHash,unexpected"), /Column without a heading is not supported/)
  assert.throws(() => read("Assigned User\nExample"), /No column heading matches/)
})
