"use client"

import { useCallback, useRef } from "react"

const ends = ["styrimp:signing-out", "styrimp:sign-in-ended", "pagehide"]

/**
 * One abort signal for each save. Sign-out, an ended sign-in and closing the page cancel it, and a form calls cancel
 * when its input is discarded. Check the signal after every await: a cancelled save sends nothing more and changes
 * nothing. A request that already left still finishes. The browser can always leave with Back pressed twice. The
 * save was asked for, so it then finishes without its form. release frees the form and must keep its identity.
 */
export function useSaveRun(release: () => void) {
  const run = useRef<AbortController>(undefined)

  const cancel = useCallback(() => {
    if (!run.current) return
    run.current.abort()
    run.current = undefined
    release()
  }, [release])

  const start = useCallback(() => {
    run.current?.abort()
    const { signal } = run.current = new AbortController()
    ends.forEach(name => window.addEventListener(name, cancel, { signal }))
    return signal
  }, [cancel])

  return { start, cancel }
}
