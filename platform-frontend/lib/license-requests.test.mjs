import assert from "node:assert/strict"
import test from "node:test"
import { submitLicenseRequests } from "./license-requests.ts"

const draft = (id) => ({ id, title: `Product ${id}`, actionType: "buy", requestedQuantity: "5", targetOfferId: "offer" })
const record = (id) => ({ id, actionType: "buy", status: "blocked_provider_writes_disabled" })
const answer = (status, body) => ({ ok: status < 400, status, json: async () => body })

test("every accepted request leaves the cart", async () => {
  const sent = []
  const result = await submitLicenseRequests("/actions", [draft("a"), draft("b")], async (url, init) => { sent.push(JSON.parse(init.body)); return answer(200, record(`r${sent.length}`)) })
  assert.deepEqual(result.submittedDraftIds, ["a", "b"])
  assert.deepEqual(result.created.map((item) => item.id), ["r2", "r1"])
  assert.deepEqual(result.notice, { tone: "success", message: "2 requests submitted." })
  assert.equal(sent[0].requestedQuantity, 5)
})

test("a refused request stays in the cart with the reason of the server", async () => {
  const answers = [answer(200, record("r1")), answer(400, { message: "The new quantity is the same as the current quantity." })]
  const result = await submitLicenseRequests("/actions", [draft("a"), draft("b")], async () => answers.shift())
  assert.deepEqual(result.submittedDraftIds, ["a"])
  assert.deepEqual(result.notice, { tone: "error", message: "1 request submitted. Not submitted: Product b: The new quantity is the same as the current quantity." })
})

for (const [name, send] of [
  ["a broken connection", async () => { throw new TypeError("fetch failed") }],
  ["a page instead of an answer", async () => ({ ok: true, status: 200, json: async () => { throw new SyntaxError("<html>") } })],
  ["an answer without a request", async () => answer(200, {})],
  ["an answer about something else", async () => answer(200, { id: "service-message", message: "Try again" })],
  ["the record of another action", async () => answer(200, { ...record("r1"), actionType: "cancel" })],
  ["a server error", async () => answer(502, { message: "Bad gateway" })],
]) {
  test(`${name} keeps the draft and does not claim that nothing arrived`, async () => {
    const result = await submitLicenseRequests("/actions", [draft("a")], send)
    assert.deepEqual(result.submittedDraftIds, [])
    assert.deepEqual(result.created, [])
    assert.deepEqual(result.notice, { tone: "error", message: "No confirmation for Product a. Check Orders before you submit again." })
  })
}
