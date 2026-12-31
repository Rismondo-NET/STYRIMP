import assert from "node:assert/strict"
import test from "node:test"
import { assignedUnknown, belowAssignedWarning, isSeatReduction, readingTime, readSeatFields, seatCountPatch, seatFacts, seatFields, withoutSeatFields } from "./assigned-seats.ts"
import { requestBody } from "./license-requests.ts"

const now = Date.parse("2027-01-15T11:00:00Z")
const typed = (assignedSeats, assignedSeatsDate = "15.01.2027", assignedSeatsTime = "11:00") => ({ assignedSeats, assignedSeatsDate, assignedSeatsTime })
const evidence = (assigned, change = {}) => ({ purchasedSeats: 10, requestedTotal: 6, assigned, belowAssigned: false, canEdit: true, ...change })

test("nothing typed is neither a reading nor an error", () => {
  for (const fields of [{}, typed(""), typed("  ", "nonsense", "")])
    assert.deepEqual(readSeatFields(fields, now), { reading: null, error: null })
})

test("the reading is Vienna time and zero is a number", () => {
  assert.deepEqual(readSeatFields(typed("0", "1.1.2027", "9:05"), now).reading, { assignedSeats: 0, readAt: "2027-01-01T08:05:00.000Z" })
  assert.equal(readSeatFields(typed("1000000", "15.07.2026", "12:00"), now).reading.readAt, "2026-07-15T10:00:00.000Z")
})

test("negative, huge, unfinished and future entries are refused", () => {
  for (const fields of [typed("-1"), typed("1.5"), typed("1000001"), typed("5", ""), typed("5", "32.01.2027"), typed("5", "15.01.2027", "24:00"), typed("5", "15.01.2027", "12:06")]) {
    const result = readSeatFields(fields, now)
    assert.equal(result.reading, null)
    assert.ok(result.error, JSON.stringify(fields))
  }
  // Vienna is one hour ahead of UTC in January. Five minutes of clock difference are accepted.
  assert.equal(readSeatFields(typed("5", "15.01.2027", "12:05"), now).error, null)
})

test("the first number fills in the time, a typed time stays", () => {
  assert.deepEqual(seatCountPatch({}, "8", now), { assignedSeats: "8", assignedSeatsDate: "15.01.2027", assignedSeatsTime: "12:00",
    assignedSeatsInstant: "2027-01-15T11:00:00.000Z" })
  assert.deepEqual(seatCountPatch(typed("8", "01.01.2027", "08:00"), "9", now), { assignedSeats: "9" })
  assert.deepEqual(seatCountPatch({}, "", now), { assignedSeats: "" })
})

test("only fewer seats than purchased count as a reduction", () => {
  assert.equal(isSeatReduction("change_quantity", "6", 10), true)
  for (const [action, requested, purchased] of [["change_quantity", "10", 10], ["change_quantity", "12", 10], ["change_quantity", "", 10],
    ["change_quantity", "6", null], ["cancel", "6", 10], ["buy", "6", undefined]])
    assert.equal(isSeatReduction(action, requested, purchased), false)
})

test("a missing entry is unknown, and an entry is always labelled as entered by staff", () => {
  const missing = Object.fromEntries(seatFacts(evidence(null, { purchasedSeats: null, requestedTotal: null })))
  assert.equal(missing["Assigned seats"], assignedUnknown)
  assert.equal(missing["Purchased seats"], "Not known")
  assert.equal(missing["Requested total"], "Not known")
  assert.equal(missing["Seat warning"], false)
  const entry = { seats: 0, readAt: "2027-01-01T08:00:00Z", enteredAt: "2027-01-01T08:01:00Z", enteredBy: "Robin Admin", olderThanSevenDays: true }
  const shown = Object.fromEntries(seatFacts(evidence(entry, { purchasedSeats: 0, belowAssigned: true })))
  assert.equal(shown["Assigned seats"], "0 · entered by staff")
  assert.equal(shown["Purchased seats"], "0")
  assert.match(shown["Assigned seats read"], /01\.01\.2027, 09:00 · older than seven days/)
  assert.equal(shown["Seat warning"], belowAssignedWarning)
  assert.deepEqual(seatFields(evidence(entry)), { assignedSeats: "0", assignedSeatsDate: "01.01.2027", assignedSeatsTime: "09:00",
    assignedSeatsInstant: "2027-01-01T08:00:00Z" })
})

test("an unchanged date and time send back the exact stored instant", () => {
  // 02:30 happens twice in Vienna on 25.10.2026. The first one is 00:30 UTC.
  const later = Date.parse("2026-10-26T00:00:00Z")
  const stored = "2026-10-25T00:30:17.25+00:00"
  const fields = seatFields(evidence({ seats: 8, readAt: stored, enteredAt: stored, enteredBy: "Robin Admin", olderThanSevenDays: false }))
  assert.equal(fields.assignedSeatsTime, "02:30")
  assert.equal(readSeatFields({ ...fields, assignedSeats: "9" }, later).reading.readAt, stored)
  // A changed time is read as typed.
  assert.equal(readSeatFields({ ...fields, assignedSeatsTime: "04:00" }, later).reading.readAt, "2026-10-25T03:00:00.000Z")
})

test("a time the clocks skipped is refused", () => {
  const result = readSeatFields(typed("5", "29.03.2026", "02:30"), now)
  assert.equal(result.reading, null)
  assert.match(result.error, /did not exist/)
  assert.equal(readSeatFields(typed("5", "29.03.2026", "03:00"), now).reading.readAt, "2026-03-29T01:00:00.000Z")
})

test("the current time replaces an old one only when asked, also in the repeated hour", () => {
  const old = typed("8", "01.01.2027", "08:00")
  assert.deepEqual({ ...old, ...seatCountPatch(old, "9", now) }, { ...old, assignedSeats: "9" })
  const first = Date.parse("2026-10-25T00:30:00Z")
  const current = { ...old, ...readingTime(first) }
  assert.equal(current.assignedSeatsDate, "25.10.2026")
  assert.equal(current.assignedSeatsTime, "02:30")
  assert.equal(readSeatFields(current, first).reading.readAt, "2026-10-25T00:30:00.000Z")
})

test("a draft without its reading keeps everything else", () => {
  assert.deepEqual(withoutSeatFields({ id: "a", ...typed("8"), assignedSeatsInstant: "x" }), { id: "a" })
})

test("a request carries the reading only when one was entered for a seat change", () => {
  const draft = { actionType: "change_quantity", requestedQuantity: "6", ...typed("8") }
  assert.equal(requestBody(draft).assignedSeats, 8)
  assert.equal(requestBody(draft).assignedSeatsReadAt, "2027-01-15T10:00:00.000Z")
  for (const other of [{ ...draft, assignedSeats: "" }, { ...draft, actionType: "cancel" }, { ...draft, actionType: "buy" }])
    assert.equal("assignedSeats" in requestBody(other), false)
})
