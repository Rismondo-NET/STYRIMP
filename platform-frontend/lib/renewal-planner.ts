import { cacheTime, currentSeats, holdSeats, notChecked, receivedSeats, seatExpiry, seatPause, type SeatAnswer, type SeatReport } from "./reducible-seats.ts"
import { viennaDayNumber } from "./datetime.ts"
import type { LicenseSubscriptionSummaryItem as Item } from "../types/customers"

export const isPlanner = (staff: boolean, renewal: string) => staff && ["30", "60", "90"].includes(renewal)

export function stalePlan(item: Item, now: number) {
  const age = now - Date.parse(item.lastSeenAt)
  return item.renewalPlan?.stale !== false || !Number.isFinite(age) || age > 48 * 3600_000
}

export function planningIssue(item: Item, canRequest: boolean, now: number) {
  const plan = item.renewalPlan, option = item.renewalRequest
  if (plan?.openRequestId) return "Check the open request in Orders."
  if (plan?.unavailableReason) return plan.unavailableReason
  if (!canRequest) return "Requests are unavailable with the current access or settings."
  if (!plan || stalePlan(item, now)) return "Sync licenses before planning a renewal."
  const date = option?.date
  const instant = Date.parse(date + "T00:00:00Z")
  if (!date || !Number.isFinite(instant) || new Date(instant).toISOString().slice(0, 10) !== date ||
      instant / 86_400_000 <= viennaDayNumber(now) || !(option.possible || option.cancellationPossible) || item.status?.trim().toLowerCase() !== "active" ||
      item.isAzurePlan || item.isUsageBased || !item.quantity || item.quantity < 1 || !Number.isInteger(item.quantity))
    return option?.reason || "Sync licenses to confirm the subscription, seats and renewal date."
  return null
}

type Listener = (report: SeatReport | null) => void
type WatchedRow = { id: string; listeners: Set<Listener> }
type Load = (id: string, signal: AbortSignal) => Promise<SeatAnswer>

/** One run per filtered view, shared by visible cells and the drawer. No automatic retries. */
export class RenewalReader {
  private watched = new Map<string, WatchedRow>()
  private waiting = new Map<string, WatchedRow>()
  private answers = new Map<string, { report: SeatReport | null; expires: number }>()
  private attempts = 0
  private running = new Map<string, AbortController>()
  private timer?: ReturnType<typeof setTimeout>
  private next = 0
  private stopped = false
  private load: Load
  private pause: typeof seatPause

  constructor(load: Load, pause = seatPause) {
    this.load = load
    this.pause = pause
  }

  watch(key: string, id: string, listener: Listener) {
    // Keep subscribers after delivery. Opening the drawer after expiry must
    // update the still-visible row as well as the new subscriber.
    const row = this.watched.get(key) ?? { id, listeners: new Set<Listener>() }
    this.watched.set(key, row)
    row.listeners.add(listener)
    const cached = this.answers.get(key)
    const now = Date.now()
    if (cached && cached.expires > now) {
      listener(cached.report && currentSeats(cached.report, now))
    } else {
      this.waiting.set(key, row)
      this.advance()
    }
    return () => {
      row.listeners.delete(listener)
      if (!row.listeners.size && this.watched.get(key) === row) {
        this.watched.delete(key)
        this.waiting.delete(key)
        this.running.get(key)?.abort()
      }
    }
  }

  private advance() {
    clearTimeout(this.timer)
    if (this.running.size >= 2) return
    for (const [key, { id, listeners }] of this.waiting) {
      if (this.running.has(key)) continue
      if (this.stopped || Date.now() < this.pause.until || this.attempts >= 50) {
        this.waiting.delete(key)
        for (const listener of listeners) listener(notChecked)
        continue
      }
      const delay = this.next - Date.now()
      if (delay > 0) {
        this.timer = setTimeout(() => this.advance(), delay)
        return
      }
      this.attempts++
      this.next = Date.now() + 200
      const controller = new AbortController()
      this.running.set(key, controller)
      void this.load(id, controller.signal).catch((): SeatAnswer => ({ report: null })).then(answer => {
        if (answer.throttled) {
          this.stopped = true
          holdSeats(answer.retryAfter, this.pause)
        }
        this.running.delete(key)
        // The row may already have returned with new listeners. Leave them queued
        // for their own attempt, even if the old transport ignored cancellation.
        if (!controller.signal.aborted) {
          const now = Date.now()
          const reading = answer.report && receivedSeats(answer.report, answer.serverDate, now)
          const expires = reading ? seatExpiry(reading) : NaN
          const report = answer.throttled ? notChecked :
            reading && Number.isFinite(expires) ? currentSeats(reading, now) : null
          if (!report?.notChecked) this.answers.set(key, { report, expires: report ? expires : now + cacheTime })
          this.waiting.delete(key)
          listeners.forEach(listener => listener(report))
        }
        this.advance()
      })
      if (this.running.size >= 2) return
    }
  }
}
