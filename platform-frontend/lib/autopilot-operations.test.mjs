import test from "node:test"
import assert from "node:assert/strict"
import { moveRequest, operationLabel, resultLabel, resultCounts, notConfirmed, removeDevices, uploadFailures } from "./autopilot-operations.ts"

test("move requests bind each selected device to its own source and pass only the explicit risk choice", () => {
  const devices = [{ id: "1", deviceGroupId: "A", serialNumber: "One" }, { id: "2", deviceGroupId: "B" }]
  assert.deepEqual(moveRequest(devices, " New ", true, false), {
    devices: [{ deviceId: "1", sourceDeviceGroupId: "A" }, { deviceId: "2", sourceDeviceGroupId: "B" }],
    targetDeviceGroupId: "New", createTarget: true, confirmNotProven: false,
  })
  assert.equal(moveRequest(devices, "C", false, true).confirmNotProven, true)
})

test("submitted, restored and unknown results do not claim a successful registration", () => {
  assert.match(operationLabel({ kind: "upload", status: "submitted" }), /awaiting results/)
  assert.match(operationLabel({ kind: "move", status: "failed", succeeded: 1, total: 3 }), /needs attention/)
  assert.equal(resultLabel("restored"), "Restored")
  assert.equal(resultLabel("unconfirmed"), "Unconfirmed")
  assert.equal(resultLabel("invalid"), "Unconfirmed")
  assert.equal(resultLabel("submitted"), "Submitted")
})

test("move progress counts successes and unsuccessful outcomes", () => {
  assert.match(operationLabel({ kind: "move", status: "importing", succeeded: 1, failed: 1, total: 3 }), /2 of 3 checked/)
})

const devices = Array.from({ length: 205 }, (_, i) => ({ id: String(i), serialNumber: "Serial " + i, deviceGroupId: "group" }))

test("every failure after the first twelve results stays visible and selected", async () => {
  const { removed, failures, uncertain } = await removeDevices(devices.slice(0, 20), "/base", async (_, init) =>
    Response.json({ results: JSON.parse(init.body).deviceIds.map((deviceId, i) => ({ deviceId, status: i < 12 ? "success" : "failed", message: "Refused" })) }))
  assert.equal(removed.size, 12)
  assert.equal(uncertain, false)
  assert.deepEqual(failures, devices.slice(12, 20).map(d => d.serialNumber + " · Refused"))
  assert.equal(removed.has("19"), false)
  const rows = devices.map((d, rowNumber) => ({ ...d, rowNumber, message: "Duplicate", windowsProductId: "private" }))
  assert.equal(uploadFailures(rows).length, 205)
  assert.equal(uploadFailures(rows).at(-1), "Row 204 · Serial 204 · Duplicate")
})

test("network and incomplete responses stop removal without replay or clearing unconfirmed devices", async () => {
  for (const interrupt of [() => { throw new Error() }, () => Response.json({ results: [] }), () => new Response(null, { status: 502 })]) {
    let calls = 0
    const result = await removeDevices(devices, "/base", async (_, init) => ++calls > 1 ? interrupt() :
      Response.json({ results: JSON.parse(init.body).deviceIds.map(deviceId => ({ deviceId, status: "success" })) }))
    assert.equal(calls, 2)
    assert.equal(result.uncertain, true)
    assert.equal(result.removed.size, 100)
    assert.equal(result.failures.length, 105)
    assert.match(result.failures.at(-1), /Not attempted/)
  }
})

test("a removal the server did not send stops without claiming an unknown outcome", async () => {
  let calls = 0
  const many = Array.from({ length: 101 }, (_, index) => ({ id: `d${index}`, serialNumber: `S${index}`, deviceGroupId: "g" }))
  const answer = (first) => async (_, init) => {
    calls++
    return Response.json({ results: JSON.parse(init.body).deviceIds.map((deviceId, index) => ({ deviceId, status: index ? "not_attempted" : first, message: "Not sent." })) })
  }
  const stopped = await removeDevices(many, "/base", answer("not_attempted"))
  assert.deepEqual([calls, stopped.uncertain, stopped.removed.size, stopped.failures.length], [1, false, 0, 101])
  const unknown = await removeDevices(many, "/base", answer("unconfirmed"))
  assert.deepEqual([calls, unknown.uncertain], [2, true])
})

test("only a refused Partner Center sign-in makes a server error definite", () => {
  assert.equal(notConfirmed(502, { error: { code: "PARTNER_CENTER_AUTHORIZATION_FAILED" } }), false)
  assert.equal(notConfirmed(502, { error: { code: "PARTNER_CENTER_NOT_SENT" } }), false)
  assert.equal(notConfirmed(502, { error: { code: "PARTNER_CENTER_RESULT_UNKNOWN" } }), true)
  assert.equal(notConfirmed(500, null), true)
  assert.equal(notConfirmed(409, null), false)
})

test("a provider limit stops further removals and says when to continue", async () => {
  const many = Array.from({ length: 101 }, (_, index) => ({ id: `d${index}`, deviceGroupId: "g" }))
  let calls = 0
  const limited = await removeDevices(many, "/base", async (_, init) => {
    calls++
    return Response.json({ retryAfterSeconds: 90, results: JSON.parse(init.body).deviceIds.map(deviceId => ({ deviceId, status: "failed" })) })
  })
  assert.deepEqual([calls, limited.uncertain, limited.failures.length], [1, false, 101])
  assert.match([...limited.notes].join(), /Try again in 2 min/)
  calls = 0
  const refused = await removeDevices(many, "/base", async () => {
    calls++
    return Response.json({}, { status: 429, headers: { "Retry-After": "245" } })
  })
  assert.equal(calls, 1)
  assert.match([...refused.notes].join(), /Try again in 5 min/)
  calls = 0
  const unsent = await removeDevices(many, "/base", async () => {
    calls++
    return Response.json({ error: { code: "PARTNER_CENTER_NOT_SENT", message: "The request was not sent." } }, { status: 502 })
  })
  assert.deepEqual([calls, unsent.uncertain, unsent.failures.length], [1, false, 101])
})

test("failed, skipped, restored and unconfirmed outcomes stay distinct", () => {
  const rows = ["failed", "unconfirmed", "restore_failed", "skipped", "restored", "moved", "unknown"].map(status => ({ status }))
  assert.deepEqual(resultCounts(rows), { failed: 2, unconfirmed: 2, restored: 1, skipped: 1 })
})
