import { useCallback, useEffect, useState } from "react"

/** `ahead` is how far the server's clock is ahead of the browser's, in milliseconds. */
type Clock = { readAt: string | null | undefined; ahead: number; now: number }
const longest = 2 ** 31 - 1

/**
 * The largest difference any answer has shown. An answer that was long on its way, or one that Back shows again, makes the server
 * look slower than it is, so it never lowers this. A browser clock that is put forward meanwhile ends deadlines too early until the
 * page is reloaded, never too late.
 */
let known = -Infinity
const estimate = (clock: Clock) => Date.now() + clock.ahead
const start = (readAt?: string | null): Clock => {
  const now = Date.now()
  let ahead = Date.parse(readAt ?? "") - now
  if (!Number.isFinite(ahead)) return { readAt, ahead: 0, now }
  // The web server renders for many people and keeps nothing between them.
  if (typeof window !== "undefined") ahead = known = Math.max(known, ahead)
  return { readAt, ahead, now: now + ahead }
}

/** The server's time as far as this page knows it, or the browser's. */
export const serverNow = () => Date.now() + (Number.isFinite(known) ? known : 0)

/** An HTTP date has whole seconds. The second counts as over, so a deadline ends early rather than late. */
export const headerTime = (value: string | null | undefined) => Date.parse(value ?? "") + 999

/** Sends as `send` does and keeps the server's time of the last answer. */
export function useAnswerTime<A extends unknown[]>(send: (...request: A) => Promise<Response>) {
  const [time, setTime] = useState<string>()
  // The list hooks read again when their sender changes, so this one stays the same.
  const read = useCallback(async (...request: A) => {
    const response = await send(...request)
    const at = headerTime(response.headers?.get("date"))
    if (Number.isFinite(at)) setTime(new Date(at).toISOString())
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
  if (clock.readAt !== readAt) setClock(start(readAt))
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
