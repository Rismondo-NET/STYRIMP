import { formatDate, formatDateTime, viennaDayNumber } from "./datetime.ts"
import { headerTime } from "./server-clock.ts"
import { renewalDay } from "./renewal-requests.ts"

/**
 * One end-of-term answer, separate from any seat numbers. The server dates it and says until when its value holds. The page
 * only compares and expires.
 */
export type TermAnswer = {
  state: string
  quantity?: number | null
  /** The last day of the term the answer belongs to, as yyyy-MM-dd. */
  termDay?: string
  /** The attempt that decided this answer. */
  attemptedAt?: string
  /** From this instant on a value is unknown. */
  expiresAt?: string
  readAt?: string
  /** Set when that attempt failed. */
  failedAt?: string
}

export type SeatReport = {
  endOfTerm?: TermAnswer
  readAt?: string
  // Local time minus the server clock. Read times and deadlines stay in their original UTC form.
  clockOffset?: number
  receivedAt?: number
  renewalInProgress?: boolean
  notChecked?: boolean
  reported: boolean
  total: number | null
  windows: { quantity: number; until: string }[]
}

export function endOfTermLabel(term?: SeatReport["endOfTerm"]) {
  switch (term?.state) {
    case "cancel": return "Cancels at term end"
    case "extended": return "Extended service term"
    case "renew": return "Renews"
    case "change":
      if (term.quantity && Number.isInteger(term.quantity) && term.quantity > 0)
        return `Renews with changes (${term.quantity} ${term.quantity === 1 ? "seat" : "seats"})`
  }
  return "Unknown"
}

/** What one answer says at this instant of the server's time. */
export function storedTerm(term: TermAnswer | null | undefined, now: number) {
  if (!term) return null
  // A value without an expiry is not one the server stands behind.
  const state = !term.failedAt && now < Date.parse(term.expiresAt ?? "") ? term.state : "unknown"
  const checked = term.readAt ?? term.attemptedAt
  return {
    state,
    label: endOfTermLabel({ state, quantity: term.quantity }),
    note: term.failedAt ? `Could not be read ${formatDateTime(term.failedAt)}` : checked ? `Checked ${formatDateTime(checked)}` : "",
  }
}

const attempted = (term: TermAnswer) => {
  const at = Date.parse(term.attemptedAt ?? "")
  return Number.isFinite(at) ? at : -Infinity
}

/** The newer attempt wins. On a tie Unknown beats a known instruction. */
export function newerTerm(kept?: TermAnswer | null, other?: TermAnswer | null): TermAnswer | undefined {
  if (!kept || !other) return kept ?? other ?? undefined
  const difference = attempted(other) - attempted(kept)
  return difference > 0 || (difference === 0 && endOfTermLabel(other) === "Unknown") ? other : kept
}

export const seatPath = (base: string, id: string) => `${base}/${encodeURIComponent(id)}/reducible-seats`

// What this page read live, per subscription, for as long as it is loaded. The list, the planner, the drawer and the
// alerts share it.
const seenTerms = new Map<string, TermAnswer>()
const seenListeners = new Set<() => void>()
let seenCount = 0
export const seenChanges = () => seenCount
export const seenTerm = (path: string | null) => path ? seenTerms.get(path) : undefined
export function seenTermOf(subscriptionId?: string) {
  if (!subscriptionId) return undefined
  const end = seatPath("", subscriptionId)
  let newest: TermAnswer | undefined
  for (const [path, term] of seenTerms) if (path.endsWith(end)) newest = newerTerm(newest, term)
  return newest
}
export function subscribeSeen(notify: () => void) {
  seenListeners.add(notify)
  return () => { seenListeners.delete(notify) }
}

/** Keeps the end of term of one live read. A failed attempt counts like a value, so nothing older comes back after it. */
export function noteTerm(path: string, report: SeatReport | null, failedAt: string) {
  const term = !report || report.renewalInProgress ? { state: "unknown", attemptedAt: failedAt, failedAt } : report.endOfTerm
  if (!term) return
  const known = seenTerms.get(path)
  if (newerTerm(known, term) === known) return
  seenTerms.set(path, term)
  seenCount++
  seenListeners.forEach(notify => notify())
}

/** The day a row shows as the end of its term, as yyyy-MM-dd in Vienna. Null when it shows none. */
export function termDayOf(termEnd?: string | null) {
  const at = Date.parse(termEnd ?? "")
  return Number.isFinite(at) ? new Date(viennaDayNumber(at) * 86_400_000).toISOString().slice(0, 10) : null
}

/**
 * An instruction counts only beside the term it belongs to. One for another day shows that the term was replaced: it is
 * still the newest attempt, and Unknown is all it says here. One without a day never takes the place of what a row with a
 * day shows. An Unknown answer, a failed read among them, only takes a claim away and always counts.
 */
function forDay(answer: TermAnswer | null | undefined, day?: string | null) {
  if (!answer || endOfTermLabel(answer) === "Unknown" || (answer.termDay ?? null) === (day ?? null)) return answer
  return answer.termDay ? { state: "unknown", attemptedAt: answer.attemptedAt } : undefined
}

/**
 * The answer that counts for one subscription: of the stored read, what this page read live and the report on screen.
 * `day` is the term day the row shows.
 */
export function decidingTerm(stored?: TermAnswer | null, seen?: TermAnswer, syncedAt?: string | null, report?: SeatReport | null,
  day?: string | null) {
  // A sync after a live read can have replaced the term. The stored read answers for the new one.
  const kept = seen && !seen.failedAt && Date.parse(syncedAt ?? "") > attempted(seen) ? undefined : seen
  const live = report?.renewalInProgress ? undefined : report?.endOfTerm
  return newerTerm(newerTerm(forDay(stored, day), forDay(kept, day)), forDay(live, day))
}

/** What may be shown now as the end of term of one subscription. Null when nothing says anything. */
export function shownTerm(now: number, stored?: TermAnswer | null, seen?: TermAnswer, report?: SeatReport | null, syncedAt?: string | null,
  day?: string | null) {
  // In a preview nothing is kept. A report that failed there speaks for itself.
  if (!seen && report !== undefined && (!report || report.renewalInProgress)) return storedTerm({ state: "unknown" }, now)
  return storedTerm(decidingTerm(stored, seen, syncedAt, report, day), now)
}

type SeatRead = { pending: boolean; failures: number; nextAt: number; controller: AbortController }
export type SeatAnswer = { report: SeatReport | null; serverDate?: string | null; throttled?: boolean; retryAfter?: string | null
  /** When the server asked Partner Center, for a read it says failed. */
  attemptedAt?: string }

export const cacheTime = 120_000
const retryDelay = 15_000, automaticRetries = 3, longestTimer = 2 ** 31 - 1

/** Seconds or an HTTP date. Anything else counts as no wait. */
export function retryAfterMs(value: string | null | undefined, now: number) {
  if (!value) return 0
  const wait = /^\d+$/.test(value.trim()) ? Number(value) * 1000 : Date.parse(value) - now
  return wait > 0 ? wait : 0
}

export const notChecked: SeatReport = { reported: false, total: null, windows: [], notChecked: true }

export function receivedSeats(report: SeatReport, serverDate: string | null | undefined, now: number): SeatReport {
  if (report.renewalInProgress) return { ...report, receivedAt: now }
  const server = headerTime(serverDate)
  if (!Number.isFinite(server)) return report
  // The response cannot predate its reading.
  return { ...report, clockOffset: now - Math.max(server, Date.parse(report.readAt ?? "") || 0) }
}

export function seatExpiry(report: SeatReport) {
  return (report.receivedAt ?? (Date.parse(report.readAt ?? "") + (report.clockOffset ?? 0))) + cacheTime
}

export function laterReading(report: SeatReport | null | undefined, other?: SeatReport | null) {
  if (report?.readAt && other?.readAt) return Date.parse(other.readAt) > Date.parse(report.readAt) ? other : report
  if (!other || !Number.isFinite(seatExpiry(other))) return report
  return !report || !Number.isFinite(seatExpiry(report)) || seatExpiry(other) > seatExpiry(report) ? other : report
}

// Reusing a cached response never extends its lifetime or a return deadline.
export function currentSeats(report: SeatReport, now: number): SeatReport {
  if (seatExpiry(report) <= now) return notChecked
  const windows = report.windows.filter(w => Date.parse(w.until) + (report.clockOffset ?? 0) > now)
  return windows.length === report.windows.length ? report :
    { ...report, windows, total: windows.reduce((sum, window) => sum + window.quantity, 0) }
}

// A 429 applies to every subscription, including reads started by the cart and drawer.
export const seatPause = { until: 0 }
const listeners = new Set<() => void>()
export function pauseUntil() { return seatPause.until > Date.now() ? seatPause.until : 0 }

export function subscribePause(notify: () => void) {
  let timer: ReturnType<typeof setTimeout>
  function update() {
    clearTimeout(timer)
    const remaining = seatPause.until - Date.now()
    if (remaining > 0) timer = setTimeout(update, Math.min(remaining, longestTimer))
    notify()
  }
  listeners.add(update)
  update()
  return () => { clearTimeout(timer); listeners.delete(update) }
}

export function holdSeats(retryAfter: SeatAnswer["retryAfter"], pause = seatPause) {
  const now = Date.now()
  pause.until = Math.max(pause.until, now + (retryAfterMs(retryAfter, now) || 60_000))
  if (pause === seatPause) listeners.forEach(notify => notify())
}

// Outlives a reader: neither a sync nor another customer in between shortens the server's Retry-After.
const heldEndpoints = new Map<string, number>()

/**
 * One lookup per key at a time. A key is the endpoint, "#" and the time of the last sync.
 * The server keeps an answer for two minutes, so it is reused that long.
 * A failed lookup is repeated three times while it is wanted, never before the server's Retry-After.
 * After that only user activity starts another one.
 */
export class SeatReader {
  private reads = new Map<string, SeatRead>()
  private wanted = new Map<string, string>()
  private visible = true
  private refresh = new Set<string>()
  private timers = new Map<string, ReturnType<typeof setTimeout>>()
  private load: (id: string, signal: AbortSignal) => Promise<SeatAnswer>
  private store: (key: string, report: SeatReport | null) => void
  private held: Map<string, number>
  private pause: typeof seatPause

  constructor(load: (id: string, signal: AbortSignal) => Promise<SeatAnswer>, store: (key: string, report: SeatReport | null) => void, held = heldEndpoints, pause = seatPause) {
    this.load = load
    this.store = store
    this.held = held
    this.pause = pause
  }

  want(items: [id: string, key: string][]) {
    this.wanted = new Map(items.map(([id, key]) => [key, id]))
    this.resume()
  }

  setVisible(visible: boolean) {
    this.visible = visible
    if (visible) this.resume()
  }

  // Each edit, focus or return to the tab allows one automatic refresh.
  // An unattended cart then expires without polling indefinitely.
  private resume() {
    this.refresh = new Set(this.wanted.keys())
    for (const key of this.wanted.keys()) this.read(key)
  }

  close() {
    for (const read of this.reads.values()) read.controller.abort()
    for (const timer of this.timers.values()) clearTimeout(timer)
    this.reads.clear()
    this.timers.clear()
    this.wanted.clear()
  }

  private read(key: string) {
    const id = this.wanted.get(key), previous = this.reads.get(key), endpoint = key.split("#")[0]
    if (!this.visible || id === undefined || previous?.pending) return
    if (previous?.failures === 0) {
      if (previous.nextAt > Date.now()) return
      // Focus can arrive before a background tab's delayed expiry timer fires.
      if (this.timers.has(key)) this.store(key, notChecked)
    }
    const readyAt = Math.max(this.pause.until, previous?.nextAt ?? 0, this.held.get(endpoint) ?? 0)
    if (Date.now() < readyAt) {
      if (!previous) this.store(key, this.pause.until > Date.now() ? notChecked : null)
      if (!previous || this.pause.until > (previous.nextAt || 0) || (previous.failures > 0 && previous.failures <= automaticRetries)) this.wake(key, readyAt)
      return
    }
    clearTimeout(this.timers.get(key))
    this.timers.delete(key)
    this.held.delete(endpoint)
    const read: SeatRead = { pending: true, failures: previous?.failures ?? 0, nextAt: 0, controller: new AbortController() }
    this.reads.set(key, read)
    void this.load(id, read.controller.signal).catch((): SeatAnswer => ({ report: null })).then(({ report: raw, serverDate, retryAfter, throttled }) => {
      if (throttled) holdSeats(retryAfter, this.pause)
      const now = Date.now(), wait = raw ? 0 : retryAfterMs(retryAfter, now)
      const report = raw && receivedSeats(raw, serverDate, now)
      if (wait) this.held.set(endpoint, Math.max(this.held.get(endpoint) ?? 0, now + wait))
      if (read.controller.signal.aborted) return
      read.pending = false
      read.failures = report ? 0 : read.failures + 1
      const automatic = !report && read.failures <= automaticRetries
      const expiry = report ? seatExpiry(report) : NaN
      read.nextAt = Number.isFinite(expiry) ? expiry : now + (automatic ? retryDelay : cacheTime)
      this.store(key, throttled ? notChecked : report && currentSeats(report, now))
      if (automatic) this.read(key)
      else if (expiry > now) this.expire(key, read)
    })
  }

  private expire(key: string, read: SeatRead) {
    this.timers.set(key, setTimeout(() => {
      if (this.reads.get(key) !== read) return
      if (Date.now() < read.nextAt) return this.expire(key, read)
      this.timers.delete(key)
      this.store(key, notChecked)
      if (this.refresh.delete(key)) this.read(key)
    }, Math.min(read.nextAt - Date.now(), longestTimer)))
  }

  // A timer may fire a moment early and cannot span more than 24 days. read() then sets the next one.
  private wake(key: string, at: number) {
    clearTimeout(this.timers.get(key))
    this.timers.set(key, setTimeout(() => {
      this.timers.delete(key)
      this.read(key)
    }, Math.min(at - Date.now() + 1000, longestTimer)))
  }
}

export function reductionSize(action: string, quantity: string, current?: number | null) {
  const target = Number(quantity)
  return action === "change_quantity" && current != null && Number.isInteger(target) && target > 0 && target < current
    ? current - target : 0
}

export function seatNotice(report: SeatReport | null | undefined, requested: number, renewalDate: string | null, now: number, renews: boolean | null = true) {
  if (report === undefined) return "Checking how many seats can be returned…"
  if (!report) return "Seat availability is temporarily unavailable."
  if (report.notChecked || seatExpiry(report) <= now) return "Returnable seats · Not checked"
  if (report.renewalInProgress) return "Renewal is in progress. Check again tomorrow."
  if (!report.reported || report.total == null) return "Microsoft does not report how many seats can be returned."

  const windows = report.windows.filter(w => Date.parse(w.until) + (report.clockOffset ?? 0) > now)
  const total = report.windows.length ? windows.reduce((sum, w) => sum + w.quantity, 0) : report.total
  const deadlines = windows.map(w => `${w.quantity} until ${formatDate(w.until)}`).join(", ")
  if (total < requested) {
    const available = total ? `Only ${total} of these ${requested} seats can be returned now${deadlines ? ` (${deadlines})` : ""}.`
      : "No seats can be returned now."
    if (renews === false) return `${available} Auto-renew is off. Check what happens at term end.`
    const day = Date.parse(renewalDate + "T00:00:00Z")
    if (renews && day / 86_400_000 > viennaDayNumber(now - (report.clockOffset ?? 0)) &&
        new Date(day).toISOString().slice(0, 10) === renewalDate)
      return `${available} The renewal date is ${renewalDay(renewalDate)}.`
    return available
  }
  const until = windows.length === 1 ? ` until ${formatDate(windows[0].until)}` : windows.length ? ` (${deadlines})` : " now"
  return `Up to ${total} ${total === 1 ? "seat" : "seats"} can be returned${until}.`
}
