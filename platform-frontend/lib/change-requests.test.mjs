import assert from "node:assert/strict"
import test from "node:test"
import {
  canPreview, previewStatus, readPreview, sentMessage, textProblem, addressProblem, adminCentre, allChecked, changeView, draftComplete, draftProblems, groups, keyFor, aboutOf, kindKeys, kinds, kindsOf, pageQuery, requestBody, subjectOf,
} from "./change-requests.ts"

const person = "ava@example.test"

test("address rules match the server's, so a mistake shows while typing", () => {
  assert.equal(addressProblem(""), "")
  for (const good of ["a@b.test", "Ava.Richter@Example.Test", "a_b-c.d@sub.example.test", "x".repeat(64) + "@example.test"]) assert.equal(addressProblem(good), "", good)
  for (const bad of ["ava", "ava@", "@example.test", "a@b@example.test", "ava@example", ".ava@example.test", "ava.@example.test", "a..b@example.test",
    "av a@example.test", "ava+tag@example.test", "ä@example.test", "x".repeat(65) + "@example.test", "ava@" + "x".repeat(44) + ".test", "ava@-bad.example.test", "ava@bad-.example.test", "ava@a..test"])
    assert.notEqual(addressProblem(bad), "", bad)
  assert.equal(addressProblem("ava@example.test ", false), "")
})

test("reserved names are refused only for new addresses", () => {
  assert.notEqual(addressProblem("Admin@example.test", true), "")
  assert.notEqual(addressProblem("postmaster@example.test", true), "")
  assert.equal(addressProblem("admin@example.test", false), "")
})

test("every kind belongs to exactly one plain-language group and has a sentence for staff", () => {
  assert.equal(kindKeys.length, 13)
  assert.deepEqual(groups.flatMap(group => kindsOf(group.key)).sort(), [...kindKeys].sort())
  const row = { kind: "", subjectAddress: person, subjectName: "Ava", containerAddress: "team@example.test", containerName: "Team", productTitle: "Product X" }
  for (const kind of kindKeys) {
    const text = kinds[kind].task({ ...row, kind })
    assert.match(text, /\.$/, kind)
    assert.ok(text.includes(person), kind)
    assert.doesNotMatch(text, /undefined|null/, kind)
  }
})

test("each kind needs exactly its fields and the form refuses the rest", () => {
  const full = { subjectAddress: person, subjectName: "Ava Richter", containerAddress: "team@example.test", containerName: "Team", productId: "P:1" }
  for (const kind of kindKeys) {
    assert.equal(draftComplete(kind, full), true, kind)
    const body = requestBody(kind, full, "key")
    assert.deepEqual(Object.keys(body).sort(), ["clientKey", "kind", ...kinds[kind].fields.map(field => field.key)].sort(), kind)
    for (const field of kinds[kind].fields) assert.equal(draftComplete(kind, { ...full, [field.key]: " " }), false, kind + field.key)
  }
  assert.equal(draftComplete("disable_user", { subjectAddress: person, note: "x".repeat(501) }), false)
  assert.equal(draftComplete("create_user", { ...full, subjectName: "x".repeat(121) }), false)
})

test("the body trims, lowercases addresses only, and leaves out an empty note", () => {
  assert.deepEqual(requestBody("create_user", { subjectAddress: " Ava@Example.Test ", subjectName: " Ava Richter ", note: "  " }, "k"),
    { clientKey: "k", kind: "create_user", subjectAddress: "ava@example.test", subjectName: "Ava Richter" })
  assert.equal(requestBody("disable_user", { subjectAddress: person, note: " Leaves on Friday. " }, "k").note, "Leaves on Friday.")
})

test("the same address on both sides is refused, and a new address cannot use a reserved name", () => {
  assert.ok(draftProblems("add_group_member", { subjectAddress: person, containerAddress: "AVA@example.test" }).containerAddress)
  assert.ok(draftProblems("create_shared_mailbox", { subjectAddress: "root@example.test", subjectName: "x" }).subjectAddress)
  assert.equal(draftProblems("add_group_owner", { subjectAddress: "admin@example.test", containerAddress: "team@example.test" }).subjectAddress, undefined)
})

test("a retry keeps its key and a changed request gets a new one", () => {
  let n = 0
  const make = () => "key-" + ++n
  const draft = { subjectAddress: person }
  const first = keyFor(undefined, "disable_user", draft, make)
  assert.equal(keyFor(first, "disable_user", { subjectAddress: " AVA@example.test " }, make).key, first.key)
  assert.equal(keyFor(first, "disable_user", { subjectAddress: "ben@example.test" }, make).key, "key-2")
  assert.equal(keyFor(first, "enable_user", draft, make).key, "key-3")
  assert.equal(keyFor(first, "disable_user", { ...draft, note: "Please hurry." }, make).key, "key-4")
})

test("the list query leaves out the default and keeps the customer only for staff", () => {
  assert.equal(pageQuery(changeView({}), undefined), "")
  assert.equal(pageQuery(changeView({ status: "approved", search: " ava ", kind: "create_user" }), "c1"), "status=approved&search=ava&kind=create_user&customerId=c1")
  assert.deepEqual(changeView({ status: "bogus", kind: "bogus", search: "x".repeat(400) }), { status: "all", kind: "", search: "x".repeat(256) })
})

test("staff links lead only to general Microsoft pages without tenant data", () => {
  for (const kind of kindKeys) {
    const { href } = adminCentre(kind)
    const url = new URL(href)
    assert.equal(url.protocol, "https:")
    assert.ok(["go.microsoft.com", "admin.exchange.microsoft.com"].includes(url.hostname), href)
    assert.doesNotMatch(href, /[0-9a-f]{8}-[0-9a-f]{4}|@|tenant|domain/i)
  }
})

test("completion needs every checklist item, and a list without one never counts as checked", () => {
  const row = { checklist: [{ code: "tenant" }, { code: "verified" }] }
  assert.equal(allChecked(row, []), false)
  assert.equal(allChecked(row, ["tenant"]), false)
  assert.equal(allChecked(row, ["verified", "tenant"]), true)
  assert.equal(allChecked({ checklist: [] }, []), false)
})

test("the list shows the address and, below it, what else the request concerns", () => {
  assert.equal(subjectOf({ kind: "create_user", subjectAddress: person, subjectName: "Ava" }), person)
  assert.equal(aboutOf({ kind: "create_user", subjectAddress: person, subjectName: "Ava" }), "Ava")
  assert.equal(aboutOf({ kind: "assign_license", subjectAddress: person, productTitle: "Product X" }), "Product X")
  assert.equal(aboutOf({ kind: "add_group_member", subjectAddress: person, containerAddress: "team@example.test" }), "team@example.test")
  assert.equal(aboutOf({ kind: "disable_user", subjectAddress: person }), "")
})

test("names exclude formatting and notes and reasons exclude direction overrides", () => {
  for (const value of ["a\u200Db", "a\u{E0001}b", "\ta"]) {
    assert.ok(draftProblems("create_user", { subjectName: value }).subjectName)
  }
  for (const note of ["\u202e", "\u2066", "\u200f", "\u061c", "\u0001"]) {
    assert.ok(textProblem(note))
    assert.equal(draftComplete("enable_user", { subjectAddress: person, note }), false)
  }
  assert.equal(textProblem("Line\n\tTwo\r"), "")
})

test("retries report the current status", () => {
  assert.match(sentMessage("completed"), /Completed/)
  assert.match(sentMessage("cancelled"), /Withdrawn/)
  assert.match(sentMessage("rejected"), /Rejected/)
  assert.match(sentMessage("approved"), /Approved/)
})

test("only staff can preview the four supported changes while the request is open", () => {
  for (const kind of kindKeys) {
    for (const status of ["pending", "approved", "completed", "cancelled", "rejected"]) {
      assert.equal(canPreview("customer", { kind, status }), false)
      assert.equal(canPreview("admin", { kind, status }), ["pending", "approved"].includes(status) &&
        ["assign_license", "remove_license", "disable_user", "create_user"].includes(kind))
    }
  }
})

test("impact is a scoped, uncached read and an unknown check cannot look passed", async () => {
  const signal = new AbortController().signal
  const data = { impact: "Possible loss of access.", syncedAt: null, manualStep: "Verify the tenant.",
    checks: [{ code: "assignment", status: "unknown", message: "Verify a direct assignment." }] }
  const result = await readPreview({ id: "request 1", customerId: "customer 2" }, async (path, init) => {
    assert.equal(path, "/api/v1/admin/customers/customer%202/change-requests/request%201/preview")
    assert.deepEqual(init, { cache: "no-store", signal })
    return Response.json(data)
  }, signal)
  assert.deepEqual(result, data)
  assert.equal(previewStatus[result.checks[0].status].label, "Not checked")
  assert.equal(previewStatus.failed.label, "Failed")
  assert.equal(previewStatus.passed.label, "Passed")
})

test("refused, missing or malformed impact results are never displayed as successful checks", async () => {
  const row = { id: "r", customerId: "c" }
  const data = { impact: "Change", syncedAt: null, manualStep: "Check manually.", checks: [] }
  for (const response of [new Response(null, { status: 403 }), Response.json({}), Response.json(data),
    Response.json({ ...data, checks: [{ code: "assignment", status: "maybe", message: "Check it." }] })]) {
    assert.equal(await readPreview(row, async () => response, new AbortController().signal), null)
  }
})
