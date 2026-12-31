import test from "node:test"
import assert from "node:assert/strict"
import { differs, formDiffers, rebase } from "./unsaved.ts"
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
  assert.equal(formDiffers({ ...saved, externalHostname: " Access.Example.Test " }, saved), false)
  const { customerHostname, ...unset } = saved
  assert.equal(customerHostname, "")
  assert.equal(formDiffers(saved, unset), false)
  for (const change of [{ externalHostname: "" }, { customerHostname: "customers.example.test" }, { deviceChanges: true }, { backgroundJobs: false }, { added: 1 }])
    assert.equal(formDiffers({ ...saved, ...change }, saved), true, JSON.stringify(change))
})

test("mail settings and branding return to clean when an edit is undone", () => {
  const saved = { enabled: true, recipients: ["a@example.test", "b@example.test"], host: "smtp.example.test", port: 587,
    security: "starttls", from: "mail@example.test", username: "mail", customerEnabled: false, brandName: "", brandColor: "", brandFooter: "" }
  const form = formValues(saved)
  assert.equal(formDiffers({ ...form, recipients: ["b@example.test", "a@example.test"] }, form), false)
  assert.equal(form.recipients[0], "a@example.test", "comparing does not reorder the list")
  for (const change of [{ recipients: ["a@example.test"] }, { port: 25 }, { username: "" }, { enabled: false }])
    assert.equal(formDiffers({ ...form, ...change }, form), true, JSON.stringify(change))
  for (const spaced of [{ host: " smtp.example.test " }, { from: "mail@example.test " }, { username: " mail" }])
    assert.equal(formDiffers({ ...form, ...spaced }, form), false, JSON.stringify(spaced))
  const brand = brandValues(saved)
  assert.equal(formDiffers({ ...brand, brandName: "  ", brandFooter: "\t " }, brand), false, "the server trims both")
  assert.equal(formDiffers({ ...brand, brandLogo: undefined, removeLogo: undefined }, brand), false)
  for (const change of [{ brandLogo: "AAAA" }, { removeLogo: true }, { brandFooter: "x" }, { customerEnabled: true }])
    assert.equal(formDiffers({ ...brand, ...change }, brand), true, JSON.stringify(change))
})

test("a new read fills untouched fields and leaves typed ones", () => {
  const previous = { host: "old.example.test", port: 587, recipients: ["a@example.test"] }
  const next = { host: "new.example.test", port: 25, recipients: ["b@example.test"] }
  assert.deepEqual(rebase({ ...previous, port: 2525 }, previous, next), { ...next, port: 2525 })
  assert.deepEqual(rebase({ ...previous, brandLogo: "AAAA" }, previous, next), { ...next, brandLogo: "AAAA" })
  const typed = { ...previous }
  assert.equal(rebase(typed, previous, structuredClone(previous)), typed, "an unchanged read keeps the same object")
})

test("one comparison decides both what is unsaved and what a new read may replace", () => {
  const previous = { recipients: ["a@example.test", "b@example.test"], brandFooter: "Footer" }
  const reordered = { ...previous, recipients: ["b@example.test", "a@example.test"], brandFooter: "Footer " }
  assert.equal(formDiffers(reordered, previous), false)
  const next = { recipients: ["c@example.test"], brandFooter: "Theirs" }
  assert.deepEqual(rebase(reordered, previous, next), next)
  assert.equal(rebase(reordered, previous, structuredClone(previous)), reordered, "an unchanged value leaves the typed field alone")
})
