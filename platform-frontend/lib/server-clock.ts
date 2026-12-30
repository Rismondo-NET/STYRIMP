import { useCallback, useEffect, useState } from "react"

/** `base` is the server time at `at`, the moment on the browser's clock when the answer arrived. */
type Clock = { readAt: string | null | undefined; at: number; base: number; now: number }
const longest = 2 ** 31 - 1

const estimate = (clock: Clock) => clock.base + Date.now() - clock.at
/** When each answer first arrived. Back shows a page with its old answer again, and its time must not start over. */
const arrived = new Map<string, number>()
const start = (readAt?: string | null): Clock => {
  const now = Date.now()
  const base = Date.parse(readAt ?? "")
  if (!readAt || !Number.isFinite(base)) return { readAt, at: now, base: now, now }
  const at = arrived.get(readAt) ?? now
  if (typeof window !== "undefined") arrived.set(readAt, at)
  return { readAt, at, base, now: base + now - at }
}

/** An answer that was long on its way does not turn the server's time back. More than two minutes is a corrected browser clock, not a delay. */
const follow = (clock: Clock, readAt?: string | null): Clock => {
  const next = start(readAt)
  const now = estimate(clock)
  const known = Number.isFinite(Date.parse(clock.readAt ?? "")) && Number.isFinite(Date.parse(readAt ?? ""))
  return known && now > next.now && now - next.now < 120_000 ? { readAt, at: Date.now(), base: now, now } : next
}

/** An HTTP date has whole seconds. The second counts as over, so a deadline ends early rather than late. */
export const headerTime = (value: string | null | undefined) => Date.parse(value ?? "") + 999

/** Sends as `send` does and keeps the server's time of the newest answer. An older answer that arrives late does not turn it back. */
export function useAnswerTime<A extends unknown[]>(send: (...request: A) => Promise<Response>) {
  const [time, setTime] = useState<string>()
  // The list hooks read again when their sender changes, so this one stays the same.
  const read = useCallback(async (...request: A) => {
    const response = await send(...request)
    const at = headerTime(response.headers?.get("date"))
    if (Number.isFinite(at)) setTime(previous => previous && Date.parse(previous) >= at ? previous : new Date(at).toISOString())
    return response
  }, [send])
  return [time, read] as const
}

/**
 * The time of the server, counted on from the moment the page was read, so a wrong clock in the browser changes nothing.
 * It moves on at each of the given instants (milliseconds since 1970, in the server's time),
 * at least every `every` milliseconds if given, when the window gets the focus and when the tab becomes visible again.
 * Without `readAt` it is the clock of the browser.
 */
export function useServerNow(readAt: string | null | undefined, instants: number[], every = 0) {
  const [clock, setClock] = useState(() => start(readAt))
  // A new answer starts from its own time. Setting it while rendering avoids showing the old time once.
  if (clock.readAt !== readAt) setClock(follow(clock, readAt))
  const key = instants.join()
  useEffect(() => {
    const move = () => setClock(current => ({ ...current, now: estimate(current) }))
    const now = estimate(clock)
    const next = key ? key.split(",").map(Number).filter(at => at > now).sort((a, b) => a - b)[0] : undefined
    // An instant can pass between the render and this effect. Then move on at once.
    const passed = key.split(",").some(at => at && Number(at) > clock.now && Number(at) <= now)
    const waits = [...(passed ? [0] : []), ...(next === undefined ? [] : [next - now + 1]), ...(every ? [every] : [])]
    const timer = waits.length ? setTimeout(move, Math.min(longest, ...waits)) : undefined
    const visible = () => { if (!document.hidden) move() }
    window.addEventListener("focus", move)
    document.addEventListener("visibilitychange", visible)
    return () => {
      clearTimeout(timer)
      window.removeEventListener("focus", move)
      document.removeEventListener("visibilitychange", visible)
    }
  }, [clock, key, every])
  return clock.now
}
