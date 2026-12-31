// The one place for dates people read or type. The API keeps ISO 8601 in UTC.
const zone = "Europe/Vienna"
const day = new Intl.DateTimeFormat("de-AT", { day: "2-digit", month: "2-digit", year: "numeric", timeZone: zone })
const clock = new Intl.DateTimeFormat("de-AT", { hour: "2-digit", minute: "2-digit", second: "2-digit", timeZone: zone })
const hourMinute = new Intl.DateTimeFormat("de-AT", { hour: "2-digit", minute: "2-digit", timeZone: zone })
const minute = new Intl.DateTimeFormat("de-AT", { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit", timeZone: zone })
const parts = new Intl.DateTimeFormat("en-CA", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23", timeZone: zone })

function format(formatter: Intl.DateTimeFormat, value: string | number | Date | null | undefined, empty: string) {
  const date = value == null || value === "" ? null : new Date(value)
  return date && !Number.isNaN(date.getTime()) ? formatter.format(date) : empty
}

export const formatTime = (value: string | number | Date | null | undefined, empty = "—") => format(clock, value, empty)
/** 14:05 in Vienna. */
export const formatHourMinute = (value: string | number | Date | null | undefined, empty = "—") => format(hourMinute, value, empty)
/** 28.12.2026 in Vienna. */
export const formatDate = (value: string | number | Date | null | undefined, empty = "—") => format(day, value, empty)
/** 28.12.2026, 14:05 in Vienna. */
export const formatDateTime = (value: string | number | Date | null | undefined, empty = "—") => format(minute, value, empty)

/** Reads 28.12.2026 (also 1.2.2026) and returns 2026-12-28, or null when there is no such day. */
export function parseDate(text: string) {
  const match = /^\s*(\d{1,2})\.\s*(\d{1,2})\.\s*(\d{4})\s*$/.exec(text)
  if (!match) return null
  const iso = `${match[3]}-${match[2].padStart(2, "0")}-${match[1].padStart(2, "0")}`
  const date = new Date(iso + "T00:00:00Z")
  return !Number.isNaN(date.getTime()) && date.toISOString().startsWith(iso) ? iso : null
}

/** Calendar days since the epoch, independent of daylight saving transitions. */
export function viennaDayNumber(value: number) {
  const p = Object.fromEntries(parts.formatToParts(value).map(part => [part.type, part.value]))
  return Date.UTC(+p.year, +p.month - 1, +p.day) / 86_400_000
}

/** The UTC time of a Vienna wall-clock time. `addDays: 1` gives the exclusive end of that day. */
export function viennaTime(isoDate: string, time = "00:00", addDays = 0) {
  const wall = Date.parse(`${isoDate}T${time}:00Z`) + addDays * 86_400_000
  const offset = (at: number) => {
    const p = Object.fromEntries(parts.formatToParts(at).map(part => [part.type, part.value]))
    return Date.UTC(+p.year, +p.month - 1, +p.day, +p.hour, +p.minute, +p.second) - at
  }
  const guess = wall - offset(wall)
  return new Date(wall - offset(guess)).toISOString()
}

/** An HTTP date has whole seconds. The second counts as over, so a deadline ends early rather than late. */
export const headerTime = (value: string | null | undefined) => Date.parse(value ?? "") + 999
