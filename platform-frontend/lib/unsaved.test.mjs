import test from "node:test"
import assert from "node:assert/strict"
import { differs, generalDiffers, mailDiffers, rebase } from "./unsaved.ts"
import { brandValues, formValues } from "./notifications.ts"

test("every field counts, including one added later, and undefined equals a missing field", () => {
  const saved = { enabled: false, port: 587, name: "", list: ["a"], nested: { days: 30 } }
  assert.equal(differs(structuredClone(saved), saved), false)
  assert.equal(differs({ name: "", nested: { days: 30 }, list: ["a"], port: 587, enabled: false }, saved), false, "field order")
  for (const change of [{ enabled: true }, { port: 0 }, { name: " " }, { list: [] }, { list: ["a", "b"] }, { nested: { days: 31 } }, { added: false }])
    assert.equal(differs({ ...saved, ...change }, saved), true, JSON.stringify(change))
  assert.equal(differs({ ...saved, brandLogo: undefined }, saved), false)
  assert.equal(differs(saved, { ...saved, added: true }), true)
  for (const [a, b] of [[null, {}], ["", null], [0, "0"], [false, undefined]]) assert.equal(differs(a, b), true)
})

test("host names compare the way they are saved and every other general setting exactly", () => {
  const saved = { externalHostname: "access.example.test", customerHostname: "", deviceChanges: false, backgroundJobs: true }
  assert.equal(generalDiffers({ ...saved, externalHostname: " Access.Example.Test " }, saved), false)
  const { customerHostname, ...unset } = saved
  assert.equal(customerHostname, "")
  assert.equal(generalDiffers(saved, unset), false)
  for (const change of [{ externalHostname: "" }, { customerHostname: "customers.example.test" }, { deviceChanges: true }, { backgroundJobs: false }, { added: 1 }])
    assert.equal(generalDiffers({ ...saved, ...change }, saved), true, JSON.stringify(change))
})

test("mail settings and branding return to clean when an edit is undone", () => {
  const saved = { enabled: true, recipients: ["a@example.test", "b@example.test"], host: "smtp.example.test", port: 587,
    security: "starttls", from: "mail@example.test", username: "mail", customerEnabled: false, brandName: "", brandColor: "", brandFooter: "" }
  const form = formValues(saved)
  assert.equal(mailDiffers({ ...form, recipients: ["b@example.test", "a@example.test"] }, form), false)
  assert.equal(form.recipients[0], "a@example.test", "comparing does not reorder the list")
  for (const change of [{ recipients: ["a@example.test"] }, { port: 25 }, { username: "" }, { enabled: false }])
    assert.equal(mailDiffers({ ...form, ...change }, form), true, JSON.stringify(change))
  const brand = brandValues(saved)
  assert.equal(differs({ ...brand, brandLogo: undefined, removeLogo: undefined }, brand), false)
  for (const change of [{ brandLogo: "AAAA" }, { removeLogo: true }, { brandFooter: "x" }, { customerEnabled: true }])
    assert.equal(differs({ ...brand, ...change }, brand), true, JSON.stringify(change))
})

test("a new read fills untouched fields and leaves typed ones", () => {
  const previous = { host: "old.example.test", port: 587, recipients: ["a@example.test"] }
  const next = { host: "new.example.test", port: 25, recipients: ["b@example.test"] }
  assert.deepEqual(rebase({ ...previous, port: 2525 }, previous, next), { ...next, port: 2525 })
  assert.deepEqual(rebase({ ...previous, brandLogo: "AAAA" }, previous, next), { ...next, brandLogo: "AAAA" })
  const typed = { ...previous }
  assert.equal(rebase(typed, previous, structuredClone(previous)), typed, "an unchanged read keeps the same object")
})
