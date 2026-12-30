import { retryAfterMs, type SeatAnswer, type SeatReport } from "./reducible-seats.ts"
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
  if (!canRequest) return "Requests are unavailable with the current access or settings."
  if (!plan || stalePlan(item, now)) return "Sync licenses before planning a renewal."
  if (plan.unavailableReason) return plan.unavailableReason
  const date = option?.date
  const instant = Date.parse(date + "T00:00:00Z")
  if (!date || !Number.isFinite(instant) || new Date(instant).toISOString().slice(0, 10) !== date ||
      instant / 86_400_000 <= viennaDayNumber(now) || !(option.possible || option.cancellationPossible) || item.status?.trim().toLowerCase() !== "active" ||
      item.isAzurePlan || item.isUsageBased || !item.quantity || item.quantity < 1 || !Number.isInteger(item.quantity))
    return option?.reason || "Sync licenses to confirm the subscription, seats and renewal date."
  return null
}

type Listener = (report: SeatReport | null) => void
type Load = (id: string, signal: AbortSignal) => Promise<SeatAnswer>
// Changing the filter or the selected customer cannot shorten a provider pause.
const provider = { until: 0 }

/** One run per filtered view, shared by visible cells and the drawer. No automatic retries. */
export class RenewalReader {
  private waiting = new Map<string, { id: string; listeners: Set<Listener> }>()
  private answers = new Map<string, SeatReport | null>()
  private running = new Map<string, AbortController>()
  private timer?: ReturnType<typeof setTimeout>
  private next = 0
  private stopped = false
  private load: Load
  private pause: typeof provider

  constructor(load: Load, pause = provider) {
    this.load = load
    this.pause = pause
  }

  watch(key: string, id: string, listener: Listener) {
    if (this.answers.has(key)) {
      listener(this.answers.get(key)!)
      return () => {}
    }
    const row = this.waiting.get(key) ?? { id, listeners: new Set<Listener>() }
    this.waiting.set(key, row)
    row.listeners.add(listener)
    this.advance()
    return () => {
      row.listeners.delete(listener)
      if (!row.listeners.size) {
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
      if (this.stopped || Date.now() < this.pause.until || this.answers.size + this.running.size >= 50) {
        this.waiting.delete(key)
        for (const listener of listeners) listener(null)
        continue
      }
      const delay = this.next - Date.now()
      if (delay > 0) {
        this.timer = setTimeout(() => this.advance(), delay)
        return
      }
      this.next = Date.now() + 200
      const controller = new AbortController()
      this.running.set(key, controller)
      void this.load(id, controller.signal).catch((): SeatAnswer => ({ report: null })).then(answer => {
        if (answer.throttled) {
          this.stopped = true
          const now = Date.now()
          this.pause.until = Math.max(this.pause.until, now + (retryAfterMs(answer.retryAfter, now) || 60_000))
        }
        const report = !controller.signal.aborted && !answer.throttled && Number.isFinite(Date.parse(answer.report?.readAt ?? ""))
          ? answer.report : null
        this.answers.set(key, report)
        this.running.delete(key)
        const current = this.waiting.get(key)
        this.waiting.delete(key)
        current?.listeners.forEach(listener => listener(report))
        this.advance()
      })
      if (this.running.size >= 2) return
    }
  }
}
