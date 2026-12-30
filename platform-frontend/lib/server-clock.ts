import { useEffect, useState } from "react"

type Clock = { readAt: string | null | undefined; at: number; now: number }
const longest = 2 ** 31 - 1

const estimate = (clock: Clock) => (clock.readAt ? Date.parse(clock.readAt) : clock.at) + Date.now() - clock.at
const start = (readAt?: string | null): Clock => {
  const at = Date.now()
  return { readAt, at, now: readAt && Number.isFinite(Date.parse(readAt)) ? Date.parse(readAt) : at }
}

/**
 * The time of the server, counted on from the moment the page was read, so a wrong clock in the browser changes nothing.
 * It moves on at each of the given instants (milliseconds since 1970, in the server's time), when the window gets the focus
 * and when the tab becomes visible again. Without `readAt` it is the clock of the browser.
 */
export function useServerNow(readAt: string | null | undefined, instants: number[]) {
  const [clock, setClock] = useState(() => start(readAt))
  // A new answer starts from its own time. Setting it while rendering avoids showing the old time once.
  if (clock.readAt !== readAt) setClock(start(readAt))
  const key = instants.join()
  useEffect(() => {
    const move = () => setClock(current => ({ ...current, now: estimate(current) }))
    const now = estimate(clock)
    const next = key ? key.split(",").map(Number).filter(at => at > now).sort((a, b) => a - b)[0] : undefined
    const timer = next === undefined ? undefined : setTimeout(move, Math.min(longest, next - now + 1))
    const visible = () => { if (!document.hidden) move() }
    window.addEventListener("focus", move)
    document.addEventListener("visibilitychange", visible)
    return () => {
      clearTimeout(timer)
      window.removeEventListener("focus", move)
      document.removeEventListener("visibilitychange", visible)
    }
  }, [clock, key])
  return clock.now
}
