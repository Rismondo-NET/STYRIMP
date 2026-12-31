// Assigned seats that staff read in the Microsoft 365 admin center and type in. STYRIMP never reads them,
// so every place that shows them says who entered them, and a missing entry is unknown, never zero.
import { formatDate, formatDateTime, formatHourMinute, parseDate, viennaTime } from "./datetime.ts"

export const maxAssignedSeats = 1_000_000
export const assignedUnknown = "Assigned seats not known"
export const belowAssignedWarning = "The requested total is below the assigned seats. Check who still needs a license before you change it."

export type SeatEvidence = {
  purchasedSeats: number | null
  requestedTotal: number | null
  assigned: { seats: number; readAt: string; enteredAt: string; enteredBy: string; olderThanSevenDays: boolean } | null
  belowAssigned: boolean
  canEdit: boolean
}

/**
 * What the person typed, kept as text until it is sent. The instant is the exact time behind a date and time that
 * were filled in, and counts only while both still show it. A wall-clock time alone is ambiguous on one autumn night.
 */
export type SeatFields = { assignedSeats?: string; assignedSeatsDate?: string; assignedSeatsTime?: string; assignedSeatsInstant?: string }

/** A reading is never kept in browser storage. */
export function withoutSeatFields<T extends SeatFields>(value: T): T {
  const rest = { ...value }
  delete rest.assignedSeats
  delete rest.assignedSeatsDate
  delete rest.assignedSeatsTime
  delete rest.assignedSeatsInstant
  return rest
}

export function readingTime(instant: string | number): SeatFields {
  return { assignedSeatsDate: formatDate(instant, ""), assignedSeatsTime: formatHourMinute(instant, ""), assignedSeatsInstant: new Date(instant).toISOString() }
}

/** The first number typed also fills in when it was read, so the person only changes it if it was earlier. */
export function seatCountPatch(fields: SeatFields, value: string, now: number): SeatFields {
  const patch: SeatFields = { assignedSeats: value }
  if (value.trim() && !fields.assignedSeatsDate && !fields.assignedSeatsTime) Object.assign(patch, readingTime(now))
  return patch
}

export function seatFields(evidence: SeatEvidence): SeatFields {
  const entry = evidence.assigned
  // The stored instant goes back unchanged unless the person changes the date or time.
  return entry ? { assignedSeats: String(entry.seats), ...readingTime(entry.readAt), assignedSeatsInstant: entry.readAt }
    : { assignedSeats: "", assignedSeatsDate: "", assignedSeatsTime: "" }
}

/** Nothing typed gives no reading and no error. The server checks the same rules again. */
export function readSeatFields(fields: SeatFields, now: number): { reading: { assignedSeats: number; readAt: string } | null; error: string | null } {
  const text = fields.assignedSeats?.trim() ?? ""
  const refuse = (error: string) => ({ reading: null, error })
  if (!text) return { reading: null, error: null }
  if (!/^\d+$/.test(text) || Number(text) > maxAssignedSeats) return refuse("Enter assigned seats as a whole number from 0 to 1.000.000.")
  const date = parseDate(fields.assignedSeatsDate ?? "")
  const time = /^\s*([01]?\d|2[0-3]):([0-5]\d)\s*$/.exec(fields.assignedSeatsTime ?? "")
  if (!date || !time) return refuse("Enter when you read the number, as DD.MM.YYYY and HH:MM.")
  const clock = `${time[1].padStart(2, "0")}:${time[2]}`
  const shows = (instant: string) => parseDate(formatDate(instant, "")) === date && formatHourMinute(instant, "") === clock
  const kept = fields.assignedSeatsInstant
  const readAt = kept && shows(kept) ? kept : viennaTime(date, clock)
  if (!shows(readAt)) return refuse("This time did not exist on that day, because the clocks went forward. Check the time.")
  if (Date.parse(readAt) > now + 5 * 60_000) return refuse("The reading time is in the future. Check the date and time.")
  return { reading: { assignedSeats: Number(text), readAt }, error: null }
}

/** A change to fewer seats than the subscription has. The number is only asked for then. */
export function isSeatReduction(actionType: string, requested: string, purchased: number | null | undefined) {
  const total = Number(requested)
  return actionType === "change_quantity" && purchased != null && Number.isInteger(total) && total >= 1 && total < purchased
}

/** The lines of a request's details. */
export function seatFacts(evidence: SeatEvidence): [label: string, value: string | false][] {
  const known = (value: number | null) => value == null ? "Not known" : String(value)
  const entry = evidence.assigned
  return [
    ["Purchased seats", known(evidence.purchasedSeats)],
    ["Requested total", known(evidence.requestedTotal)],
    ["Assigned seats", entry ? `${entry.seats} · entered by staff` : assignedUnknown],
    ["Assigned seats read", entry ? `${formatDateTime(entry.readAt)}${entry.olderThanSevenDays ? " · older than seven days" : ""}` : false],
    ["Entered by", entry ? entry.enteredBy : false],
    ["Seat warning", evidence.belowAssigned && belowAssignedWarning],
  ]
}
