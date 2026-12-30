import { formatDateTime, formatHourMinute } from "./datetime.ts"

const shortest = 1000, longest = 24 * 3_600_000, unknown = 60_000

/**
 * How long Partner Center asked to wait, from a Retry-After header (seconds or an HTTP date). The API already sends whole
 * seconds. A missing, invalid or past value gives a minute, so a retry button never stays locked or opens at once.
 */
export function retryDelay(header: string | null | undefined, now: number) {
  const text = header?.trim() ?? ""
  const wait = /^\d+$/.test(text) ? Number(text) * 1000 : text ? Date.parse(text) - now : NaN
  return Number.isFinite(wait) && (wait > 0 || /^\d+$/.test(text)) ? Math.min(Math.max(wait, shortest), longest) : unknown
}

/** The time until which nothing should be sent again, or null when the answer is not a throttle. */
export function busyUntil(response: { status: number; headers: { get(name: string): string | null } }, now: number) {
  return response.status === 429 ? now + retryDelay(response.headers.get("retry-after"), now) : null
}

/** "Try again after 14:35" in Vienna time. A wait of more than half a day names the day as well. */
export function retryLabel(retryAt: number, now: number) {
  return `Try again after ${retryAt - now > 12 * 3_600_000 ? formatDateTime(retryAt) : formatHourMinute(retryAt)}`
}

/** A refusal that says when to try again. */
export class Busy extends Error {
  retryAt: number
  constructor(message: string, retryAt: number) {
    super(message)
    this.retryAt = retryAt
  }
}
