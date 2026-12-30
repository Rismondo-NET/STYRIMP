import { formatDate } from "./datetime.ts"

export type SeatReport = {
  endOfTerm?: { state: string; quantity?: number | null }
  readAt?: string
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

type SeatRead = { pending: boolean; failures: number; nextAt: number; controller: AbortController }
export type SeatAnswer = { report: SeatReport | null; throttled?: boolean; retryAfter?: string | null }

export const cacheTime = 120_000
const retryDelay = 15_000, automaticRetries = 3, longestTimer = 2 ** 31 - 1

/** Seconds or an HTTP date. Anything else counts as no wait. */
export function retryAfterMs(value: string | null | undefined, now: number) {
  if (!value) return 0
  const wait = /^\d+$/.test(value.trim()) ? Number(value) * 1000 : Date.parse(value) - now
  return wait > 0 ? wait : 0
}

export const notChecked: SeatReport = { reported: false, total: null, windows: [], notChecked: true }

// Reusing a cached response never extends its lifetime or a return deadline.
export function currentSeats(report: SeatReport, now: number): SeatReport {
  if (report.readAt && Date.parse(report.readAt) + cacheTime <= now) return notChecked
  const windows = report.windows.filter(w => Date.parse(w.until) > now)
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
 * After that only a later change to the cart starts another one.
 */
export class SeatReader {
  private reads = new Map<string, SeatRead>()
  private wanted = new Map<string, string>()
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
    if (id === undefined || previous?.pending) return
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
    void this.load(id, read.controller.signal).catch((): SeatAnswer => ({ report: null })).then(({ report, retryAfter, throttled }) => {
      if (throttled) holdSeats(retryAfter, this.pause)
      const now = Date.now(), wait = report ? 0 : retryAfterMs(retryAfter, now)
      if (wait) this.held.set(endpoint, Math.max(this.held.get(endpoint) ?? 0, now + wait))
      if (read.controller.signal.aborted) return
      read.pending = false
      read.failures = report ? 0 : read.failures + 1
      const automatic = !report && read.failures <= automaticRetries
      const readAt = Date.parse(report?.readAt ?? "")
      read.nextAt = report && Number.isFinite(readAt) ? readAt + cacheTime : now + (automatic ? retryDelay : cacheTime)
      this.store(key, throttled ? notChecked : report && currentSeats(report, now))
      if (automatic) this.read(key)
    })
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

export function seatNotice(report: SeatReport | null | undefined, requested: number, termEnd: string | null, now: number, renews: boolean | null = true) {
  if (report === undefined) return "Checking how many seats can be returned…"
  if (!report || report.notChecked || (report.readAt && Date.parse(report.readAt) + cacheTime <= now)) return "Seat availability is temporarily unavailable."
  if (report.renewalInProgress) return "Renewal is in progress. Check again tomorrow."
  if (!report.reported || report.total == null) return "Microsoft does not report how many seats can be returned."

  const windows = report.windows.filter(w => Date.parse(w.until) > now)
  const total = report.windows.length ? windows.reduce((sum, w) => sum + w.quantity, 0) : report.total
  const deadlines = windows.map(w => `${w.quantity} until ${formatDate(w.until)}`).join(", ")
  if (total < requested) {
    const when = termEnd && Date.parse(termEnd) > now ? ` on ${formatDate(termEnd)}` : ""
    if (!renews) return `${total ? `Only ${total} of these ${requested} seats can be returned now${deadlines ? ` (${deadlines})` : ""}.` : "No seats can be returned now."}${renews === null ? when && ` The current term ends${when}.` : " Auto-renew is off. Check what happens at term end."}`
    if (!total) return `No seats can be returned now. Try again at renewal${when}.`
    return `Only ${total} of these ${requested} seats can be returned now${deadlines ? ` (${deadlines})` : ""}. The rest is possible at renewal${when}.`
  }
  const until = windows.length === 1 ? ` until ${formatDate(windows[0].until)}` : windows.length ? ` (${deadlines})` : " now"
  return `Up to ${total} ${total === 1 ? "seat" : "seats"} can be returned${until}.`
}
