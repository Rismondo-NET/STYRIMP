import { useEffect, useState } from "react"

/** `base` is the server time at `at`, the moment on the browser's clock when the answer arrived. */
type Clock = { readAt: string | null | undefined; at: number; base: number; now: number }
const longest = 2 ** 31 - 1

const estimate = (clock: Clock) => clock.base + Date.now() - clock.at
const start = (readAt?: string | null): Clock => {
  const at = Date.now()
  const base = readAt && Number.isFinite(Date.parse(readAt)) ? Date.parse(readAt) : at
  return { readAt, at, base, now: base }
}

/**
 * The time of the server, counted on from the moment the page was read, so a wrong clock in the browser changes nothing.
 * It moves on at each of the given instants (milliseconds since 1970, in the server's time), when the window gets the focus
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
