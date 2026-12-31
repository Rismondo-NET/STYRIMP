import assert from "node:assert/strict"
import test from "node:test"
import { manualSteps } from "./change-request-steps.ts"
import {
  impactOf, readPreview, suspendedRequest, sentMessage, textProblem, addressProblem, manualGuide, allChecked, changeView, draftComplete, draftProblems, groups, keyFor, aboutOf, kindKeys, kinds, kindsOf, pageQuery, requestBody, subjectOf,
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

test("manual steps cover every request field exactly and leave no empty instructions or placeholders", () => {
  const values = { subjectAddress: person, subjectName: "Service & <Ops>", containerAddress: "team@example.test",
    containerName: "O'Brien ${test} <a> & \"$", productId: "P:1", productTitle: "Product X" }
  assert.deepEqual(Object.keys(manualSteps).sort(), [...kindKeys].sort())
  for (const kind of kindKeys) {
    const row = { ...requestBody(kind, values, "key"), status: "approved", note: "Ignore this note" }
    if (row.productId) row.productTitle = values.productTitle
    const guide = manualGuide("admin", row, manualSteps)
    assert.equal(guide.missing, false, kind)
    const keys = kinds[kind].fields.map(field => field.key)
    if (row.productId) keys.push("productTitle")
    assert.deepEqual(guide.values.map(field => field.key).sort(), keys.sort(), kind)
    for (const field of guide.values) {
      assert.equal(field.value, values[field.key], kind)
      assert.ok(field.label.trim(), kind)
      for (const blank of [null, undefined, " "])
        assert.equal(manualGuide("admin", { ...row, [field.key]: blank }, manualSteps).missing, true, kind + field.key)
    }
    for (const text of [guide.centre.label, guide.path, guide.before, guide.change, guide.verify, guide.undo]) {
      assert.ok(text.trim(), kind)
      assert.doesNotMatch(text, /[{}]|undefined|null|\b(?:buy|purchase|PowerShell)\b|https?:/i, kind)
    }
    assert.ok(["https://admin.microsoft.com/", "https://admin.exchange.microsoft.com/", "https://entra.microsoft.com/"].includes(guide.centre.href), kind)
  }
})

test("manual steps are staff only and start open only after approval", () => {
  for (const kind of kindKeys) {
    for (const status of ["pending", "approved", "completed", "cancelled", "rejected"]) {
      const row = { kind, status, subjectAddress: person }
      assert.equal(manualGuide("customer", row, manualSteps), null)
      assert.equal(manualGuide("admin", row), null)
      assert.equal(manualGuide("admin", row, manualSteps).expanded, status === "approved")
    }
  }
})

test("manual changes preserve separate permissions, owners and account safeguards", () => {
  for (const kind of ["add_mailbox_member", "remove_mailbox_member"]) {
    assert.match(manualSteps[kind].change, /Full Access.*Send As.*unchanged/)
  }
  assert.match(manualSteps.add_mailbox_member.before, /sign-in is blocked/)
  assert.doesNotMatch(manualSteps.remove_mailbox_member.before, /license/)
  assert.match(manualSteps.remove_group_owner.before, /Stop.*last owner/)
  assert.match(manualSteps.remove_group_owner.verify, /other owner remains/)
  assert.match(manualSteps.disable_user.change, /Open sessions may continue/)
  assert.match(manualSteps.create_user.verify, /initial password.*outside STYRIMP/)
  assert.match(manualSteps.assign_license.before, /no seat is free/)
  assert.match(manualSteps.remove_license.before, /listed directly/)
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

test("only staff see impact for the four supported changes while the request is open", () => {
  for (const kind of kindKeys) {
    for (const status of ["pending", "approved", "completed", "cancelled", "rejected"]) {
      assert.equal(impactOf("customer", { kind, status }), undefined)
      assert.equal(Boolean(impactOf("admin", { kind, status })), ["pending", "approved"].includes(status) &&
        ["assign_license", "remove_license", "disable_user", "create_user"].includes(kind))
    }
  }
  assert.match(kinds.remove_license.impact, /lose access.*data/)
  assert.match(kinds.disable_user.impact, /open sessions/)
})

const signal = new AbortController().signal
const assign = { kind: "assign_license", status: "approved", id: "request 1", customerId: "customer 2" }
const block = { ...assign, kind: "disable_user" }
const facts = (row, body) => readPreview(row, async () => Response.json(body), signal)

test("only assignment and sign-in block need an additional read", async () => {
  let calls = 0
  for (const row of [{ ...assign, kind: "create_user" }, { ...assign, kind: "remove_license" },
    ...["completed", "rejected", "cancelled"].map(status => ({ ...block, status }))])
    assert.equal(await readPreview(row, () => { calls++ }, signal), null)
  assert.equal(calls, 0)
})

test("purchased seats show the inventory time in Vienna and leave availability to Microsoft 365", async () => {
  const result = await readPreview(assign, async (path, init) => {
    assert.equal(path, "/api/v1/admin/customers/customer%202/change-requests/request%201/preview")
    assert.deepEqual(init, { cache: "no-store", signal })
    return Response.json({ inventory: "current", purchasedSeats: 17, syncedAt: "2026-12-30T07:00:00Z" })
  }, signal)
  assert.match(result.message, /17 purchased seats.*30.12.2026, 08:00.*how many seats are free/)
  for (const [inventory, label] of [["missing", "No seat count"], ["stale", "out of date"], ["failed", "sync failed"]]) {
    const { message } = await facts(assign, { inventory, purchasedSeats: 17 })
    assert.ok(message.includes(label))
    assert.doesNotMatch(message, /17|0 seats/)
  }
})

test("a block warns about matching addresses and singles out the last approved administrator", async () => {
  assert.equal(await facts(block, { matchesAuthor: false, administrator: null }), null)
  const author = await facts(block, { matchesAuthor: true, administrator: null })
  assert.equal(author.warning, true)
  assert.match(author.message, /request author/)
  const admin = await facts(block, { matchesAuthor: false, administrator: "oneOfMany" })
  assert.match(admin.message, /approved STYRIMP administrator/)
  assert.doesNotMatch(admin.message, /last|request author/)
  const both = await facts(block, { matchesAuthor: true, administrator: "last" })
  assert.match(both.message, /request author.*last approved STYRIMP administrator.*Do not block/)
})

test("a missing administrator address calls for an access check even without a match", async () => {
  const result = await facts(block, { matchesAuthor: false, administrator: null, administratorAddressMissing: true })
  assert.equal(result?.warning, true)
  assert.match(result.message, /no saved address for at least one approved administrator.*Microsoft 365.*another administrator keeps access/)
  assert.doesNotMatch(result.message, /request author|matches|Confirm the account/)
})

test("a missing author address alone calls for account confirmation", async () => {
  const result = await facts(block, { matchesAuthor: false, administrator: null, authorAddressMissing: true })
  assert.equal(result?.warning, true)
  assert.match(result.message, /no saved address for the request author.*Confirm the account/)
  assert.doesNotMatch(result.message, /administrator|matches/)
})

test("missing addresses and known matches appear together, including the last administrator warning", async () => {
  const last = await facts(block, { matchesAuthor: false, administrator: "last", authorAddressMissing: true })
  assert.match(last.message, /matches.*last approved STYRIMP administrator.*no saved address for the request author.*Do not block/)
  const partial = await facts(block, { matchesAuthor: true, administrator: "oneOfMany", administratorAddressMissing: true })
  assert.match(partial.message, /matches the request author and an approved STYRIMP administrator.*no saved address.*another administrator keeps access.*Confirm the account/)
  const both = await facts(block, { matchesAuthor: false, administrator: null, authorAddressMissing: true, administratorAddressMissing: true })
  assert.match(both.message, /no saved address for the request author and at least one approved administrator.*another administrator keeps access.*Confirm the account/)
})

const unavailable = { message: "Could not read the saved details. Reopen this request to try again.", warning: true }

test("a current inventory with zero purchased seats is unusable", async () => {
  assert.deepEqual(await facts(assign, { inventory: "current", purchasedSeats: 0, syncedAt: "2026-12-30T07:00:00Z" }), unavailable)
})

for (const status of [503, 403]) {
  test(`a ${status} without a suspension message shows the local read warning`, async () => {
    const result = await readPreview(block, async () => Response.json({ message: "Other error" }, { status }), signal)
    assert.deepEqual(result, unavailable)
  })
}

for (const status of [404, 409]) {
  test(`a ${status} says the request is no longer open`, async () => {
    const result = await readPreview(block, async () => new Response(null, { status }), signal)
    assert.deepEqual(result, { message: "This request is no longer open. Refresh the list.", warning: true })
  })
}

test("refused, failed and malformed reads have a local message distinct from no match", async () => {
  const denied = await readPreview(block, async () => Response.json({ message: suspendedRequest }, { status: 403 }), signal)
  assert.match(denied.message, /Reactivate/)
  for (const response of [new Response(null, { status: 403 }), Response.json({}), Response.json({ matchesAuthor: false }),
    Response.json({ matchesAuthor: false, administrator: null, administratorAddressMissing: "yes" })]) {
    const result = await readPreview(block, async () => response, signal)
    assert.equal(result.warning, true)
    assert.match(result.message, /Could not read/)
    assert.doesNotMatch(result.message, /permission|sign-in/)
  }
  assert.equal((await facts(assign, { inventory: "current", purchasedSeats: null, syncedAt: null })).warning, true)
})
