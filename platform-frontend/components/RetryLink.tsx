"use client"

import { useEffect, useState } from "react"
import { retryLabel } from "@/lib/retry-wait"

/**
 * A link that tries again. While Partner Center asks to wait it is a disabled button that names the time, because an
 * earlier try is refused again and starts another wait.
 */
export default function RetryLink({ href, wait }: { href: string; wait?: { seconds: number; until: number } }) {
  const seconds = wait?.seconds ?? 0
  const [ready, setReady] = useState(!seconds)
  // The server fixed the time, so the label reads the same in the browser. The timer counts from this browser's own clock.
  const label = wait ? retryLabel(wait.until, wait.until - seconds * 1000) : ""
  useEffect(() => {
    if (!seconds) return
    const timer = window.setTimeout(() => setReady(true), seconds * 1000)
    return () => window.clearTimeout(timer)
  }, [seconds])
  const classes = "ui-button ui-button-default ui-button-size-default auth-secondary-button"
  return ready
    ? <a href={href} className={classes}>Try again</a>
    : <button type="button" className={classes} disabled title="Partner Center asked to wait. Times are Vienna time.">{label}</button>
}
