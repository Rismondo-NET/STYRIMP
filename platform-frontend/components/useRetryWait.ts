"use client"

import { useCallback, useEffect, useRef, useState } from "react"
import { busyUntil, laterWait, retryLabel } from "@/lib/retry-wait"

/** The time before which a retry is pointless. A button that retries is locked until then. */
export function useRetryWait(initial?: { until: number; seconds: number }) {
  // The start is kept, so the label does not read the clock while rendering. A time the server fixed is shown the same in the browser.
  const [wait, setWait] = useState(() => initial ? { until: initial.until, since: initial.until - initial.seconds * 1000 } : { until: 0, since: 0 })
  const until = wait.until
  useEffect(() => {
    if (!until) return
    const timer = window.setTimeout(() => setWait({ until: 0, since: 0 }), Math.max(0, until - Date.now()))
    return () => window.clearTimeout(timer)
  }, [until])
  const latest = useRef(until)
  const set = useCallback((value: number) => {
    latest.current = Math.max(latest.current, value)
    setWait(current => laterWait(current, value, Date.now()))
  }, [])
  /** For a function that started before the answer arrived and still sees the old state. */
  const isWaiting = useCallback(() => latest.current > Date.now(), [])
  /** Reads a 429 answer. Returns whether Partner Center asked to wait. */
  const note = useCallback((response: { status: number; headers: { get(name: string): string | null } }) => {
    const value = busyUntil(response, Date.now())
    if (value) set(value)
    return value !== null
  }, [set])
  return { waiting: until > 0, isWaiting, set, note, label: until ? retryLabel(until, wait.since) : "" }
}
